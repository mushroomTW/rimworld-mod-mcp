using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol;

namespace RimWorldModMcp.Server.Tests;

/// <summary>工具清單與 schema 的契約：名稱與參數名一變，agent 的提示與工作流程就會失效。</summary>
public sealed partial class ToolContractTests
{
    private McpServerFixture _server = null!;

    [GeneratedRegex("^[a-z][a-z0-9_]*$")]
    private static partial Regex SnakeCasePattern();

    [SetUp]
    public async Task SetUp() => _server = await McpServerFixture.StartAsync();

    [TearDown]
    public async Task TearDown() => await _server.DisposeAsync();

    /// <summary>README 與 server instructions 列出的工具，一個都不能少、也不能多出未文件化的。</summary>
    [Test]
    public async Task ExposesTheDocumentedToolSet()
    {
        var tools = await _server.Client.ListToolsAsync();

        string[] expected =
        [
            "rimworld_status",
            "search_defs", "read_def", "read_symbol", "list_symbols",
            "search_source", "read_source_file", "find_def_usages", "find_code_relations", "find_class_bindings",
            "list_installed_mods",
            "run_test_cycle", "test_status", "stop_test", "list_test_diagnostics",
        ];

        Assert.Equal(expected.Order(), tools.Select(t => t.Name).Order());
    }

    /// <summary>參數一律 snake_case：LLM 呼叫端對 camelCase 與 snake_case 混用的 schema 最容易打錯。</summary>
    [Test]
    public async Task AllParametersAreSnakeCase()
    {
        var tools = await _server.Client.ListToolsAsync();
        var pattern = SnakeCasePattern();
        var offenders = new List<string>();

        foreach (var tool in tools)
        {
            if (!tool.JsonSchema.TryGetProperty("properties", out var properties))
            {
                continue;
            }

            offenders.AddRange(properties.EnumerateObject()
                .Where(p => !pattern.IsMatch(p.Name))
                .Select(p => $"{tool.Name}.{p.Name}"));
        }

        Assert.Empty(offenders);
    }

    [Test]
    public async Task EveryToolAndParameterHasADescription()
    {
        var tools = await _server.Client.ListToolsAsync();
        var missing = new List<string>();

        foreach (var tool in tools)
        {
            if (string.IsNullOrWhiteSpace(tool.Description))
            {
                missing.Add(tool.Name);
            }

            if (!tool.JsonSchema.TryGetProperty("properties", out var properties))
            {
                continue;
            }

            missing.AddRange(properties.EnumerateObject()
                .Where(p => !p.Value.TryGetProperty("description", out var d) || string.IsNullOrWhiteSpace(d.GetString()))
                .Select(p => $"{tool.Name}.{p.Name}"));
        }

        Assert.Empty(missing);
    }

    /// <summary>
    /// 未知參數必須被拒絕而不是靜默忽略——打錯參數名拿到一大包無關結果，
    /// 比一行錯誤訊息貴得多。
    /// </summary>
    [Test]
    public async Task UnknownArgumentsAreRejectedWithTheValidNames()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _server.CallAsync("test_status", new Dictionary<string, object?> { ["wait_for"] = "Playing" }));

        Assert.Contains("Unknown parameter(s) for test_status: wait_for", error.Message);
        Assert.Contains("wait_for_state", error.Message);
        Assert.Contains("wait_seconds", error.Message);
    }

    [Test]
    public async Task UnknownArgumentsAreRejectedForZeroParameterTools()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _server.CallAsync("rimworld_status", new Dictionary<string, object?> { ["bogus"] = true }));

        Assert.Contains("Unknown parameter(s) for rimworld_status: bogus", error.Message);
        Assert.Contains("This tool takes no parameters.", error.Message);
    }

    [Test]
    public async Task ListInstalledModsReturnsStructuredEmptyListWithoutGame()
    {
        var result = await _server.CallAsync("list_installed_mods");

        Assert.Equal(0, result.GetProperty("count").GetInt32());
        Assert.Equal(0, result.GetProperty("total").GetInt32());
        Assert.False(result.GetProperty("limit_reached").GetBoolean());
    }

    /// <summary>關係圖還沒建好時明確回報 graph_indexed=false，而不是回一個看似「沒有呼叫端」的空結果。</summary>
    [Test]
    public async Task CodeRelationsReportTheGraphIsNotBuiltYet()
    {
        var result = await _server.CallAsync(
            "find_code_relations", new Dictionary<string, object?> { ["symbol"] = "Verse.Pawn", ["relation"] = "callers" });

        Assert.False(result.GetProperty("graph_indexed").GetBoolean());
        Assert.Equal(0, result.GetProperty("total").GetInt32());
        Assert.False(result.TryGetProperty("symbol", out _));
    }

    [TestCase(null, null)]
    [TestCase("  ", "")]
    [TestCase("CompProperties_Refuelable", "Gun_Revolver")]
    public async Task ClassBindingsNeedExactlyOneOfClassOrDef(string? className, string? defName)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _server.CallAsync(
            "find_class_bindings", new Dictionary<string, object?> { ["class_name"] = className, ["def_name"] = defName }));

        Assert.Contains("exactly one of class_name or def_name", error.Message);
    }

    /// <summary>驗證經 MCP 傳輸後的四個旗標及 JSON 型別，避免 SDK 預設值掩蓋缺漏。</summary>
    [Test]
    public async Task EveryToolDeclaresAllFourBooleanHintsMatchingItsBehavior()
    {
        var tools = await _server.Client.ListToolsAsync();
        var expected = new Dictionary<string, (bool ReadOnly, bool Destructive, bool Idempotent, bool OpenWorld)>
        {
            ["rimworld_status"] = (true, false, true, false),
            ["search_defs"] = (true, false, true, false),
            ["read_def"] = (true, false, true, false),
            ["read_symbol"] = (true, false, true, false),
            ["list_symbols"] = (true, false, true, false),
            ["search_source"] = (false, true, true, false),
            ["read_source_file"] = (true, false, true, false),
            ["find_def_usages"] = (false, true, true, false),
            ["find_code_relations"] = (false, true, true, false),
            ["find_class_bindings"] = (true, false, true, false),
            ["list_installed_mods"] = (true, false, true, false),
            ["run_test_cycle"] = (false, true, false, true),
            ["test_status"] = (true, false, true, false),
            ["stop_test"] = (false, true, true, false),
            ["list_test_diagnostics"] = (true, false, true, false),
        };

        Assert.Equal(expected.Keys.Order(), tools.Select(t => t.Name).Order());

        foreach (var tool in tools)
        {
            var json = JsonSerializer.SerializeToElement(tool.ProtocolTool, McpJsonUtilities.DefaultOptions);
            Assert.True(json.TryGetProperty("annotations", out var annotations), tool.Name);
            var hints = expected[tool.Name];
            AssertHint("readOnlyHint", hints.ReadOnly);
            AssertHint("destructiveHint", hints.Destructive);
            AssertHint("idempotentHint", hints.Idempotent);
            AssertHint("openWorldHint", hints.OpenWorld);

            void AssertHint(string name, bool value)
            {
                Assert.True(annotations.TryGetProperty(name, out var hint), $"{tool.Name}.{name}");
                Assert.Equal(value ? JsonValueKind.True : JsonValueKind.False, hint.ValueKind);
            }
        }
    }
}
