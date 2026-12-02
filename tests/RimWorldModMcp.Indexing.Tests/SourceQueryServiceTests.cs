using Microsoft.Data.Sqlite;
using RimWorldModMcp.Core.Paths;
using RimWorldModMcp.Indexing.Query;
using RimWorldModMcp.Indexing.Storage;

namespace RimWorldModMcp.Indexing.Tests;

public sealed class SourceQueryServiceTests : IDisposable
{
    private readonly string _root;
    private readonly IndexDatabase _database;
    private readonly SqliteConnection _connection;

    public SourceQueryServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "rwmm-query-" + Guid.NewGuid().ToString("n")[..12]);
        var store = new StoreDirectories(Path.Combine(_root, "data"), Path.Combine(_root, "cache"));
        _database = new IndexDatabase(store);
        _connection = _database.Open();

        SourceFileRepository.Insert(_connection, "Assembly-CSharp", "Verse/Thing.cs",
            "public class Thing\n{\n    public void TryStartJob() { }\n}\n");
        SourceFileRepository.Insert(_connection, "Assembly-CSharp", "RimWorld/Pawn.cs",
            "public class Pawn\n{\n    public void EndCurrentJob() { }\n}\n");
        SourceFileRepository.Insert(_connection, "mod:pkg:Extra:abcd", "Extra/Widget.cs",
            "public class Widget\n{\n    public void TryStartJob() { }\n}\n");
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

    /// <summary>
    /// file_pattern 的 glob 轉換曾經完全失效（先跳脫再替換找不到目標序列），
    /// 任何帶樣式的搜尋都靜默回傳零筆。
    /// </summary>
    [Test]
    public void FilePatternNarrowsResults()
    {
        var hits = SourceQueryService.Search(_connection, "class", "Verse/*", 10).Hits;

        Assert.NotEmpty(hits);
        Assert.All(hits, hit => Assert.StartsWith("Verse/", hit.File, StringComparison.Ordinal));
    }

    /// <summary>
    /// regex 的 alternation 不能被翻成 FTS 的隱含 AND——那會把只含其中
    /// 一支的檔案在候選階段就濾掉，regex 根本沒機會執行。
    /// </summary>
    /// <summary>
    /// 遊戲搜尋不能混入 Mod 的原始碼：多版本 Mod 的同一行會重複好幾次，
    /// 而且呼叫端以為自己查的是遊戲本體。Mod 搜尋則一定帶組件樣式。
    /// </summary>
    [Test]
    public void GameSearchExcludesModAssembliesAndTrimsIndentation()
    {
        var hits = SourceQueryService.Search(_connection, "TryStartJob", null, 10).Hits;

        Assert.Equal(["Assembly-CSharp"], hits.Select(hit => hit.Assembly).Distinct().ToArray());
        Assert.Equal("public void TryStartJob() { }", hits[0].Text);

        var modHits = SourceQueryService.Search(_connection, "TryStartJob", null, 10, assemblyLike: "mod:pkg:%").Hits;

        Assert.Equal(["mod:pkg:Extra:abcd"], modHits.Select(hit => hit.Assembly).Distinct().ToArray());
    }

    [Test]
    public void AlternationFindsFilesContainingEitherBranch()
    {
        var hits = SourceQueryService.Search(_connection, "TryStartJob|EndCurrentJob", null, 10).Hits;

        var files = hits.Select(hit => hit.File).Distinct().ToList();

        Assert.Contains("Verse/Thing.cs", files);
        Assert.Contains("RimWorld/Pawn.cs", files);
    }

    /// <summary>
    /// alternation 的候選必須用 FTS 的 OR 取聯集：退回全掃時只看前 limit*4 個檔，
    /// 目標排在大量檔案後面就會靜默漏掉（實戰中 Framework 級體量必中）。
    /// 目標刻意在 50 個 filler 之後插入（rowid 在後），舊 fallback（前 40 個檔）
    /// 必然看不到它們；只有 OR 聯集能召回。
    /// </summary>
    [Test]
    public void AlternationRecallsTargetsBeyondTheFallbackWindow()
    {
        for (var i = 0; i < 50; i++)
        {
            SourceFileRepository.Insert(_connection, "Assembly-CSharp", $"Filler/Noise{i:00}.cs",
                $"public class Noise{i:00}\n{{\n    public void Fill{i:00}() {{ }}\n}}\n");
        }

        SourceFileRepository.Insert(_connection, "Assembly-CSharp", "Late/Alpha.cs",
            "public class Alpha\n{\n    public void TryStartJob() { }\n}\n");
        SourceFileRepository.Insert(_connection, "Assembly-CSharp", "Late/Beta.cs",
            "public class Beta\n{\n    public void EndCurrentJob() { }\n}\n");

        var hits = SourceQueryService.Search(_connection, "TryStartJob|EndCurrentJob", null, 10).Hits;

        var files = hits.Select(hit => hit.File).Distinct().ToList();

        Assert.Contains("Late/Alpha.cs", files);
        Assert.Contains("Late/Beta.cs", files);
    }

    /// <summary>
    /// 分組寫法 (a|b) 的關鍵字也要能抽出，不能退回全掃。
    /// 50 個 filler 保證全掃的前 40 個檔看不到目標。
    /// </summary>
    [Test]
    public void GroupedAlternationUsesTheFtsIndex()
    {
        for (var i = 0; i < 50; i++)
        {
            SourceFileRepository.Insert(_connection, "Assembly-CSharp", $"Filler/G{i:00}.cs",
                $"public class G{i:00}\n{{\n    public void Fill{i:00}() {{ }}\n}}\n");
        }

        SourceFileRepository.Insert(_connection, "Assembly-CSharp", "Late/Gamma.cs",
            "public class Gamma\n{\n    public void DeregisterZone() { }\n}\n");

        var hits = SourceQueryService.Search(_connection, "(DeregisterZone|Delete)", null, 10).Hits;

        Assert.Contains(hits, hit => hit.File == "Late/Gamma.cs");
    }

    /// <summary>
    /// 群組或 lookaround 內部的 alternation 是「條件」不是「分支」：
    /// Foo(Bar|Baz)?、Foo(?!Bar) 的 Bar 不是必定出現，抽成必要關鍵字
    /// 會把只含 Foo 的檔案在候選階段就濾掉（靜默漏召回）。
    /// 50 個 filler 在目標之前插入（rowid 在前）：全掃 fallback 只看前 limit*4=40 個檔，
    /// 目標排在後面必然看不到；只有「抽到 Foo、走 FTS」能召回。
    /// </summary>
    [TestCase(@"RenderZone(Quick|Slow)?")]
    [TestCase(@"RenderZone(?!Async)")]
    public void AlternationInsideGroupDoesNotExcludeThePrefix(string pattern)
    {
        for (var i = 0; i < 50; i++)
        {
            SourceFileRepository.Insert(_connection, "Assembly-CSharp", $"Filler/Dum{i:00}.cs",
                $"public class Dum{i:00}\n{{\n    public void Dum{i:00}() {{ }}\n}}\n");
        }

        // 只含 RenderZone、不含 Quick／Slow／Async 的檔案：群組與 lookahead 都是條件，
        // 切分支（Foo(Bar / Baz)?）或抽成必現詞（Bar）都會把它濾掉。
        SourceFileRepository.Insert(_connection, "Assembly-CSharp", "Only/FooOnly.cs",
            "public class FooOnly\n{\n    public void RenderZone() { }\n}\n");

        var hits = SourceQueryService.Search(_connection, pattern, null, 10).Hits;

        Assert.Contains(hits, hit => hit.File == "Only/FooOnly.cs");
    }

    /// <summary>
    /// 必要群組內的分支 Foo(Bar|Baz)：候選階段放大到「含 Foo」的所有檔，
    /// regex 自己負責精確比對；把分支切成 Foo(Bar / Baz) 雖然對
    /// FooBar 仍可召回，但關鍵字變成 Foo AND Bar，含 Foo 的其他檔
    /// 會在候選階段消失，等於把 regex 的決定權提前搶走。
    /// </summary>
    [Test]
    public void AlternationInsideRequiredGroupStillFindsTheTarget()
    {
        for (var i = 0; i < 50; i++)
        {
            SourceFileRepository.Insert(_connection, "Assembly-CSharp", $"Filler/Dum{i:00}.cs",
                $"public class Dum{i:00}\n{{\n    public void Dum{i:00}() {{ }}\n}}\n");
        }

        SourceFileRepository.Insert(_connection, "Assembly-CSharp", "Only/ZoneQuick.cs",
            "public class ZoneQuick\n{\n    public void RenderZoneQuick() { }\n}\n");

        // 對照組：regex 只認 FooBar/FooBaz，純 Foo 不該命中，但候選必須包含它（由 FTS 抽出 Foo 提供）。
        SourceFileRepository.Insert(_connection, "Assembly-CSharp", "Only/PlainZone.cs",
            "public class PlainZone\n{\n    public void RenderZone() { }\n}\n");

        var hits = SourceQueryService.Search(_connection, @"RenderZone(Quick|Slow)", null, 10).Hits;

        Assert.Contains(hits, hit => hit.File == "Only/ZoneQuick.cs");
        Assert.DoesNotContain(hits, hit => hit.File == "Only/PlainZone.cs");
    }

    /// <summary>組件過濾必須在 SQL 層生效，Mod 的搜尋才不會被遊戲本體的命中擠掉。</summary>
    [Test]
    public void AssemblyFilterRestrictsResults()
    {
        var hits = SourceQueryService.Search(_connection, "TryStartJob", null, 10, assemblyLike: "mod:pkg:%").Hits;

        Assert.NotEmpty(hits);
        Assert.All(hits, hit => Assert.StartsWith("mod:pkg:", hit.Assembly, StringComparison.Ordinal));
    }

    /// <summary>
    /// 關鍵字抽取曾把 \bFoo\b 抽成 bFoo：反斜線被拿掉、b 黏上去，
    /// FTS 零候選、regex 沒機會跑，最常見的 regex 寫法直接靜默回零筆。
    /// </summary>
    [Test]
    public void WordBoundaryPatternFindsTheIdentifier()
    {
        var hits = SourceQueryService.Search(_connection, @"\bTryStartJob\b", null, 10).Hits;

        Assert.Contains(hits, hit => hit.File == "Verse/Thing.cs");
    }

    /// <summary>
    /// regex 本來就會命中識別字的子字串，候選階段也必須找得到（trigram tokenizer）；
    /// unicode61 以整個識別字為 token，Pistol 永遠找不到 Autopistol。
    /// </summary>
    [Test]
    public void SubstringOfAnIdentifierIsFound()
    {
        var hits = SourceQueryService.Search(_connection, "StartJob", null, 10).Hits;

        Assert.Contains(hits, hit => hit.File == "Verse/Thing.cs");
    }

    /// <summary>可選片段與字元類裡的字面不是必定出現，抽成必要關鍵字會把正確的檔案濾掉。</summary>
    [TestCase(@"(Missing)?EndCurrentJob")]
    [TestCase(@"EndCurrentJo[bB]")]
    [TestCase(@"EndCurrentJobs?")]
    [TestCase(@"^\s*public void EndCurrentJob\(\)")]
    // 巢狀群組：外層可選或外層是 alternation 時，內層字面同樣不是必定出現。
    [TestCase(@"(Missing(Inner))?EndCurrentJob")]
    [TestCase(@"EndCurrent(Qzq(Xyz)?|Job)")]
    // \k<name> 的群組名與 \p{...} 的 Unicode 類別名都不是來源文字。
    [TestCase(@"(?<word>End)CurrentJob\k<word>?")]
    [TestCase(@"\p{IsBasicLatin}EndCurrentJob")]
    public void OptionalPartsDoNotExcludeCandidates(string pattern)
    {
        var hits = SourceQueryService.Search(_connection, pattern, null, 10).Hits;

        Assert.Contains(hits, hit => hit.File == "RimWorld/Pawn.cs");
    }

    /// <summary>
    /// Windows 上反編譯輸出是 \r\n 換行；只以 \n 切行時每行尾端殘留 \r，
    /// 使用 $ 錨點的模式在 Windows 上一律零筆。
    /// </summary>
    [Test]
    public void EndAnchorMatchesCrLfSource()
    {
        SourceFileRepository.Insert(_connection, "Assembly-CSharp", "Verse/CrLf.cs",
            "public class CrLf\r\n{\r\n    public int Speed = 1;\r\n}\r\n");

        var hits = SourceQueryService.Search(_connection, @"Speed = 1;$", null, 10).Hits;

        Assert.Contains(hits, hit => hit.File == "Verse/CrLf.cs" && hit.Line == 3);
    }

    /// <summary>正常搜尋必須明確回報「預算沒有用完」——結果是完整的。</summary>
    [Test]
    public void NormalSearchReportsThatTheBudgetWasNotExhausted()
    {
        var result = SourceQueryService.Search(_connection, "TryStartJob", null, 10);

        Assert.False(result.BudgetExceeded);
        Assert.NotEmpty(result.Hits);
    }

    /// <summary>
    /// 災難性回溯必須變成**可操作**的訊息，而不是讓 RegexMatchTimeoutException 直接逸出。
    ///
    /// <para>
    /// 呼叫端是 LLM，它會照著訊息調整模式；只回「RegEx engine has timed out」
    /// 它不知道要做什麼。這個測試刻意用真的會爆炸的模式（40 個 a 之後接 '!'，
    /// 對 <c>^(a+)+$</c> 是 2^40 等級的回溯），所以會實際等滿 5 秒的逾時。
    /// </para>
    /// </summary>
    [Test]
    public void CatastrophicBacktrackingBecomesAnActionableTimeout()
    {
        SourceFileRepository.Insert(_connection, "Assembly-CSharp", "Verse/Slow.cs", new string('a', 40) + "!");

        var error = Assert.Throws<TimeoutException>(() => SourceQueryService.Search(_connection, "^(a+)+$", null, 10));

        Assert.Contains("Simplify it", error.Message, StringComparison.Ordinal);
        Assert.Contains("Verse/Slow.cs", error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// F01：目標排在多個不符檔案之後時，分頁必須能找到它，而不是在固定候選窗後靜默截斷。
    /// 舊實作只看前 limit*4 個檔：5 個不符檔 + 目標，limit=1 時目標永遠看不到，
    /// 卻同時回報零筆、未達上限、未超預算（誤導為「不存在」）。
    /// </summary>
    [Test]
    public void TargetBeyondTheOldCandidateWindowIsFoundByPaging()
    {
        for (var i = 0; i < 5; i++)
        {
            SourceFileRepository.Insert(_connection, "Assembly-CSharp", $"Paging/Noise{i}.cs",
                $"public class PagingNoise{i}\n{{\n    public void NothingHere{i}() {{ }}\n}}\n");
        }

        SourceFileRepository.Insert(_connection, "Assembly-CSharp", "Paging/Target.cs", "42\n");

        var result = SourceQueryService.Search(_connection, @"^\d+$", null, 1);

        Assert.False(result.BudgetExceeded);
        Assert.Null(result.IncompleteReason);
        Assert.Single(result.Hits);
        Assert.Equal("Paging/Target.cs", result.Hits[0].File);
    }

    /// <summary>
    /// F03：負向後顧與具名群組的內容不可被當成必需關鍵字。
    /// `(?&lt;!Async)RenderZone` 的 Async 只是條件，`(?&lt;capture&gt;RenderZone)` 的 capture 只是組名；
    /// 把它們當必現詞會在 FTS 預篩選就剔除正確檔案，regex 沒機會執行。
    /// </summary>
    [TestCase("(?<!Async)RenderZone")]
    [TestCase("(?<capture>RenderZone)")]
    [TestCase("(?'capture'RenderZone)")]
    [TestCase("(?i)RenderZone")]
    [TestCase("(?i:RenderZone)")]
    public void LookbehindAndNamedGroupDoNotBecomeRequiredKeywords(string pattern)
    {
        SourceFileRepository.Insert(_connection, "Assembly-CSharp", "Verse/Zone.cs",
            "public class Zone\n{\n    public void RenderZone() { }\n}\n");

        var result = SourceQueryService.Search(_connection, pattern, "Verse/Zone.cs", 10);

        Assert.Contains(result.Hits, hit => hit.File == "Verse/Zone.cs");
    }

    [Test]
    public void DeeplyNestedParenthesesDoNotStackOverflow()
    {
        SourceFileRepository.Insert(_connection, "Assembly-CSharp", "Verse/Deep.cs", "public class Deep { }\n");

        // 超過舊遞迴上限的深層括號不應造成 StackOverflowException。
        var nested = new string('(', 500) + "Deep" + new string(')', 500);
        var result = SourceQueryService.Search(_connection, nested, "Verse/Deep.cs", 10);

        Assert.Single(result.Hits);
    }
}
