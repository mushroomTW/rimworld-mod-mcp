using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RimWorldModMcp.Core;
using RimWorldModMcp.Core.Paths;
using RimWorldModMcp.Diagnostics;
using RimWorldModMcp.Indexing;

// stdout 屬於 MCP 協定，除了 JSON-RPC 之外不得寫入任何東西。
// 開發用的診斷輸出一律走 stderr。

var command = args.Length > 0 ? args[0] : "stdio";

return command switch
{
    "detect" => Detect(),
    "stdio" => await RunStdioAsync(args.Length > 0 ? args[1..] : []),
    "daemon" => await RunDaemon(),
    _ => UnknownCommand(command),
};

static int UnknownCommand(string command)
{
    Console.Error.WriteLine($"Unknown command: {command}. Available: stdio (default) | daemon | detect");
    return 2;
}

static int Detect()
{
    var locator = new RimWorldLocator();
    var paths = locator.Detect();

    var payload = new Dictionary<string, object?>
    {
        ["install_root"] = paths.InstallRoot,
        ["unsupported"] = paths.UnsupportedMessage,
        ["executable"] = paths.Executable,
        ["managed_dir"] = paths.ManagedDir,
        ["data_dir"] = paths.DataDir,
        ["mods_dir"] = paths.ModsDir,
        ["workshop_dir"] = paths.WorkshopDir,
        ["player_log"] = paths.PlayerLog,
        ["mods_config"] = paths.ModsConfig,
        ["prefs_xml"] = paths.PrefsXml,
        ["bridge_port"] = locator.BridgePort(),
    };

    var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
    Console.Error.WriteLine(json);

    return paths.HasManagedAndData ? 0 : 1;
}

// 診斷 daemon：接收遊戲內 Bridge 的 NDJSON 並監看 Player.log。
// 由 run_test_cycle 自動啟動，不需要使用者手動執行。
static async Task<int> RunDaemon()
{
    var store = new StoreDirectories();
    var locator = new RimWorldLocator();
    var records = new DaemonRecordStore(store);
    var listener = new DaemonListener(locator.BridgePort(), new TestSessionRegistry(store), records);

    using var cancellation = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };

    // 埠被佔用由 DaemonListener 自己降級成僅日誌模式處理，不會拋到這裡。
    await listener.RunAsync(cancellation.Token);
    return 0;
}

// 以 stdio 傳輸執行 MCP server。
static async Task<int> RunStdioAsync(string[] args, CancellationToken cancellationToken = default)
{
    // 用 CreateEmptyApplicationBuilder 而不是 CreateApplicationBuilder：
    // 後者會去讀工作目錄的 appsettings.json，而這個工具以 dotnet tool 安裝時，
    // 工作目錄是使用者的 Mod 資料夾——會撿到完全不相干的設定檔。
    var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings
    {
        Args = args,
    });

    // stdout 屬於 MCP 協定。任何寫到 stdout 的日誌都會讓 JSON-RPC 解析失敗，全部導向 stderr。
    builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);

    // 預設只報警告，避免干擾。排查問題時可用 RIMWORLD_MOD_MCP_LOG_LEVEL=Debug
    builder.Logging.SetMinimumLevel(
        Enum.TryParse<LogLevel>(Environment.GetEnvironmentVariable("RIMWORLD_MOD_MCP_LOG_LEVEL"), ignoreCase: true, out var level)
            ? level
            : LogLevel.Warning);

    builder.Services.AddRimWorldCore();
    builder.Services.AddRimWorldIndexing();
    builder.Services.AddRimWorldDiagnostics();
    builder.Services.AddHostedService<RimWorldModMcp.Server.SourceIndexResumer>();

    builder.Services
        .AddMcpServer(options =>
        {
            options.ServerInfo = new ModelContextProtocol.Protocol.Implementation
            {
                Name = "rimworld-mod-mcp",
                Version = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "0.1.0",
            };

            // 工作流程放這裡而不是散在各工具描述裡：每一輪都要送全部工具的 schema，
            // 描述越長每輪成本越高；instructions 只在 initialize 送一次。
            options.ServerInstructions = """
                RimWorld 1.7 mod dev server (Core/DLC Defs, game C# API, decompiled installed mods, isolated test runner).
                Workflow:
                1. Init: call rimworld_status first. Stale/corrupt indexes rebuild automatically on the next query; source full-text continues in the background.
                2. Game research: search_defs -> read_def (Core/DLC XML); read_symbol / list_symbols (C# API); find_code_relations (callers incl. virtual dispatch, callees, transitive subtypes, overrides; prefer over regex for "who calls/extends X"); find_class_bindings (Def XML <-> C# class, with ParentName inheritance); search_source (regex over decompiled code); find_def_usages (XML + XxxDefOf); read_source_file (page full file).
                3. Mod analysis (local/Workshop, incl. DLL-only): list_installed_mods(package_id, include_details=true) for packageId and path -> search_source(package_id) to decompile/index its DLLs (poll until indexing=false) -> scope list_symbols/read_symbol/read_source_file with assembly=mod:<packageId>. Mod XML is unindexed: read from path or use find_def_usages(package_id).
                4. Test loop: run_test_cycle -> test_status(wait_for_state=Playing) -> poll list_test_diagnostics(since_at=latest_at, since_sequence=latest_sequence, wait_seconds>0) -> stop_test(confirm=true). Pass run_id when multiple sessions are active.
                """;
        })
        .WithStdioServerTransport()
        .WithToolsFromAssembly(serializerOptions: RimWorldModMcp.Server.Tools.ToolJson.Options)
        .WithRequestFilters(filters => filters.AddCallToolFilter(RimWorldModMcp.Server.Tools.UnknownArgumentFilter.Reject));

    await builder.Build().RunAsync(cancellationToken);
    return 0;
}
