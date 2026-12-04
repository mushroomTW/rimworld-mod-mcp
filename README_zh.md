# rimworld-mod-mcp

[![M8ven Score](https://m8ven.ai/badge/mcp/mushroomtw/rimworld-mod-mcp)](https://m8ven.ai/mcp/mushroomtw/rimworld-mod-mcp)
[![MCP](https://img.shields.io/badge/MCP-Model_Context_Protocol-blue)](https://modelcontextprotocol.io/)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

完全在本機執行的 [Model Context Protocol](https://modelcontextprotocol.io/) server，讓 Claude Code、Codex 等 MCP client 能研究 RimWorld 的 API 與 Def、檢視已安裝的 Mod，並在隔離環境中測試。

本專案的設計靈感來自 [Modmixer](https://github.com/lebek/modmixer)，但屬獨立實作：不含 Modmixer 的原始碼、不相依於 Modmixer，也不會與 Modmixer 或任何其他外部服務通訊。

> 本專案**不包含 Steam Workshop 發佈、上傳或任何外部內容傳輸功能**。

[English](README.md)

## 特色

- 支援 Windows、macOS 與 Linux，發佈為 Self-Contained 單一執行檔（亦可從原始碼安裝為全域 dotnet tool）。
- **直接讀取 IL metadata 建立符號索引**——數秒內即可解析約十萬個符號，提供完整繼承鏈與真實型別簽章。
- SQLite FTS5 全文索引涵蓋 Def、符號與反編譯後的原始碼。
- 採用 `ICSharpCode.Decompiler` 於行程內進行反編譯，無須安裝額外外部工具或工具鏈。
- 透過獨立的暫存存檔目錄與目錄連結（Windows Junction / Unix Symlink）測試 Mod，完全不影響本機真實存檔與遊戲設定。
- 整合遊戲內 Bridge 與 `Player.log` 診斷；若 Bridge 無法連線仍自動回退至 `Player.log`，並明確回報原因而非靜默降級。
- Bridge 同時即時回報**遊戲內狀態**（主選單或遊戲中、地圖是否載入、tick、暫停狀態、長時間載入、開啟的對話框等），讓 Agent 能明確等待地圖完全載入後再驗收測試，不必依賴日誌沉默盲猜。
- Bridge 以原始碼形式隨工具內嵌發佈，於執行 `run_test_cycle` 時依使用者本機安裝的遊戲組件自動編譯。
- 遊戲檔案、反編譯結果、符號索引與診斷資訊全部保留在本機。

## 系統需求

- 本機已合法安裝的 RimWorld 1.7（不支援 1.6）
- [.NET SDK 10](https://dotnet.microsoft.com/download)：供 `run_test_cycle`（建置 Bridge）以及從原始碼安裝使用

> [!NOTE]
> 發佈的 Release 執行檔為 Self-Contained，執行伺服器本體無需預先安裝 .NET Runtime。遊戲內 Bridge 以原始碼內嵌於工具中；`run_test_cycle` 首次執行時會依偵測到的本機 RimWorld 組件就地編譯一次（此步驟需要 .NET SDK），之後若 Bridge 原始碼或遊戲版本未變更則持續沿用。本 repository 本身不包含任何 RimWorld 專有二進位檔。

RimWorld 1.7 不再運行於 Unity 引擎架構下，而是直接運行於 .NET 10，其核心組件位於遊戲安裝根目錄。遊戲內 Bridge 針對本機偵測到的組件進行編譯；你自己的 C# Mod 則以 `net10.0` 為目標框架（例如透過 `Krafs.Rimworld.Ref` NuGet 套件參考 RimWorld API）。

## 安裝

### 請 agent 協助安裝

如果你使用 Claude Code、Codex 或其他 coding agent，可以直接把安裝交給它，貼上這段提示：

```text
請依照 https://github.com/mushroomTW/rimworld-mod-mcp 的 README 幫我安裝 rimworld-mod-mcp：
從最新 Release 下載適合我平台的執行檔，放到固定資料夾，
並在我的 MCP client 中註冊名為 "rimworld"、參數為 "stdio" 的 MCP server。
接著呼叫 rimworld_status 確認有偵測到 RimWorld。
```

agent 會下載檔案、寫入 client 設定並驗證。若新的 server 沒有出現，請重新啟動或重新載入 MCP client。

### 從 Release 下載（推薦）

到[最新版 Release](https://github.com/mushroomTW/rimworld-mod-mcp/releases/latest) 下載對應平台的執行檔：

| 平台 | 檔案 |
| --- | --- |
| Windows x64 | `rimworld-mod-mcp-<版本>-win-x64.exe` |
| macOS（Apple Silicon） | `rimworld-mod-mcp-<版本>-osx-arm64` |
| Linux x64 | `rimworld-mod-mcp-<版本>-linux-x64` |

這一個檔案就是整個工具：不需要 .NET Runtime，遊戲內 Bridge 也內嵌在裡面（`run_test_cycle` 第一次需要時才解到快取目錄）。放在任何位置，讓 MCP client 指向它即可。

macOS 與 Linux 下載後要加上執行權限。macOS 可能因為執行檔未經公證而擋下它，清除一次隔離標記即可：

```bash
chmod +x rimworld-mod-mcp-*-osx-arm64
xattr -d com.apple.quarantine rimworld-mod-mcp-*-osx-arm64
```

### 從原始碼安裝

作為 dotnet tool 全域安裝：

```bash
dotnet pack src/RimWorldModMcp.Server -c Release -o ./nupkg
dotnet tool install -g RimWorldModMcp --add-source ./nupkg
```

或發佈為 Self-Contained 單一執行檔（與 Release 的建置方式相同）：

```bash
# Windows (x64)
dotnet publish src/RimWorldModMcp.Server -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o ./publish

# macOS (Apple Silicon)
dotnet publish src/RimWorldModMcp.Server -c Release -r osx-arm64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o ./publish

# Linux (x64)
dotnet publish src/RimWorldModMcp.Server -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o ./publish
```

> **注意**：發佈產物另外包含 `bridge/` 目錄。執行檔本身不需要它（Bridge 已內嵌），但若它與執行檔位於同層，會優先於內嵌的那份使用。

## MCP client 設定

讓 command 指向下載的執行檔——見 [local-build.mcp.json](examples/local-build.mcp.json)：

```json
{
  "mcpServers": {
    "rimworld": {
      "command": "C:\\path\\to\\rimworld-mod-mcp-<版本>-win-x64.exe",
      "args": ["stdio"]
    }
  }
}
```

macOS 與 Linux 改填下載檔案的絕對路徑。若從原始碼安裝為 dotnet tool，`rimworld-mod-mcp` 會在 PATH 上，設定不需要絕對路徑：

```json
{
  "mcpServers": {
    "rimworld": {
      "command": "rimworld-mod-mcp",
      "args": ["stdio"]
    }
  }
}
```

`run_test_cycle` 接受任何本機 Mod 目錄路徑，不設寫入邊界——寫入範圍的把關交給 MCP client 的權限機制與你自己。

範本在 [examples/](examples/)：[Claude Code](examples/claude-code.mcp.json)、[Codex](examples/codex-mcp.toml)、[自訂埠與遊戲路徑](examples/custom-port.mcp.json)。

## 首次使用

1. 在 MCP client 設定好 server。
2. 呼叫 `rimworld_status`，確認 RimWorld 已被偵測到。
3. 直接開始查詢。第一次呼叫查詢工具時會自動建立索引（Def 與符號索引只要數秒）；之後遊戲更新或索引資料庫損毀時，也會用同樣方式自動重建，不需要呼叫任何重建工具。原始碼全文索引會在背景繼續，完成前 `search_source` 會回報 `source_indexed: false`。

## 工具

### 研究遊戲

| 工具 | 用途 |
| --- | --- |
| `rimworld_status` | 偵測到的路徑與索引狀態。`index.source_index` 說明原始碼全文索引是進行中、失敗（`error`）還是完成。 |
| `search_defs` | 以名稱、標籤或描述搜尋 Def。 |
| `read_def` | 讀取單一 Def 的完整 XML。抽象 Def 用它的 `Name` 屬性查。 |
| `read_symbol` | 查詢符號的簽章、完整繼承鏈與介面，可選擇一併反編譯原始碼。精確命中優先：有精確命中時不再混入子字串命中，只在 `partial_count` 計數。`assembly` 可限定單一組件（或多版本 Mod 的其中一個版本）。零命中時回 `suggestions`。 |
| `list_symbols` | 不靠關鍵字瀏覽：給 namespace 列出其中的頂層型別與子 namespace，給型別列出它的成員。parent 不存在時報錯而不是回空清單。 |
| `search_source` | 以正規表示式（.NET 語法，一律不分大小寫）搜尋反編譯後的原始碼：預設搜遊戲本體，給 `package_id` 則搜一個已安裝的 Mod（首次會在背景反編譯，`indexing=true` 代表稍後再試）。`assembly`（例如 `1.7/`）可只搜 Mod 其中一個版本的 DLL。優先用簡單字面量（`CurTimeSpeed`）；`a|b` 取聯集。 |
| `read_source_file` | 用搜尋結果回傳的 `assembly` 與 `file` 讀取完整反編譯檔案（遊戲或 Mod），支援以行數分頁（`start_line`＋`max_bytes`）。若查無結果可先確認 `source_indexed` 是否建置完成。 |
| `find_def_usages` | 找出一個 Def 被引用的位置：XML 交叉引用，以及 C# 中透過 `XxxDefOf.<defName>` 使用它的程式碼（在反編譯原始碼中搜尋，`indexing=true` 表示稍後重試）。預設查遊戲本體，帶 `package_id` 則查某個已安裝的 Mod（它的 Def XML 會當場掃描）。手寫 `Languages/` 翻譯前先用它驗證欄位。 |
| `find_code_relations` | 從 IL 建出的 C# 關係圖：`callers`（含經由被覆寫的基底或介面成員呼叫的位置，標 `via_base`）、`callees`、`subtypes`（用 `depth` 展開遞移子類別）與 `overrides`。能找到文字搜尋漏掉的呼叫，例如 `needs[i].NeedInterval()`。預設查遊戲本體，帶 `package_id` 則查某個已安裝的 Mod。遊戲的關係圖在索引重建後於背景建立，通常數秒內完成（見 `rimworld_status` 的 `graph_indexed`）。 |
| `find_class_bindings` | Def XML 與 C# 類別之間的連結（`thingClass`、`<li Class="...">`、`inspectorTabs`…），並沿 `ParentName` 展開繼承。給 `class_name` 列出用到該類別的 Def，給 `def_name` 列出 Def 最終生效的類別（含繼承而來的）。帶 `package_id` 時掃描該 Mod 的 Defs（只含 Def 自己寫的綁定）。 |

### 已安裝的 Mod

| 工具 | 用途 |
| --- | --- |
| `list_installed_mods` | 列出本機與 Workshop 的 Mod。用 `package_id` 過濾、`limit`／`offset` 分頁；`include_details` 才附路徑、相依與版本欄位。 |

`search_source` 與 `find_def_usages` 第一次帶 `package_id` 指定某個已安裝 Mod 時，會在背景反編譯並索引它（完成後 `read_symbol`、`list_symbols` 與 `read_source_file` 也能查詢該 Mod）。每個組件的鍵為 `mod:<packageId>:<DLL 相對路徑>`，例如 `mod:cj.rimtalk:1.7/Assemblies/RimTalk.dll`。

工具集刻意只保留 AI coding agent 自己做不到的事：查詢遊戲與其他 Mod 的 Def 與反編譯原始碼、在隔離環境啟動遊戲測試。建檔案、用 `dotnet build` 建置、版本快照這類 agent 原生就能做的事不提供工具——版本管理請用 Git。

### 測試與診斷

| 工具 | 用途 |
| --- | --- |
| `run_test_cycle` | 在隔離環境啟動 RimWorld 測試 Mod。遊戲內手感（時間流速、渲染顯示）這類靜態分析測不到的驗收正是它的主場。可以同時跑多個場次，各有自己的 `run_id`。 |
| `test_status` | 目前場次的狀態：Bridge 與 daemon 是否正常，以及 `game`——Bridge 最後回報的遊戲內狀態（`program_state` Entry／MapInitializing／Playing、`map_loaded`、`tick`、`paused`、`time_speed`、`loading`、`open_windows`、`colonists`、`age_ms`）。傳 `wait_for_state=Playing` 可以一直等到地圖載入完成。 |
| `stop_test` | 停止場次並清理，需要 `confirm: true`。 |
| `list_test_diagnostics` | 列出收集到的錯誤與警告。輪詢時帶 `since_at`／`since_sequence`（上一次的 `latest_at`／`latest_sequence`）與 `wait_seconds` 做 long-poll，只拿新的而不是整份重讀。要完整堆疊時調高 `max_text_length`。 |

`test_status`、`stop_test`、`list_test_diagnostics` 可以帶選填的 `run_id`。省略時用本 MCP server 啟動、仍在進行的唯一場次（或 server 重啟前留下的場次，再不然就是本 server 最近一次的場次）；符合的不只一個時會要求指定 `run_id`。

## 索引的三個層次

索引刻意分層，讓最有用的資料最快就緒：

| 層次 | 內容 | 耗時 |
| --- | --- | --- |
| 1 | Def XML 與 IL metadata 符號 | 秒級，過期時自動重建 |
| 2 | 單一成員反編譯 | 毫秒級，`read_symbol` 隨用隨算 |
| 3 | 全組件反編譯的原始碼全文索引 | 分鐘級，背景執行 |

第一層完成後，Def 搜尋、符號查詢、繼承鏈與 `read_symbol` 就全部可用；只有 `search_source`、`read_source_file` 與 `find_def_usages` 的 C# 部分需要等第三層。`find_code_relations` 只需等關係圖，它在同一個背景任務中最先建立，通常數秒內完成。

## 測試場次如何隔離

- `-savedatafolder` 指向暫存目錄，不碰使用者的存檔與設定。
- 自產的 `ModsConfig.xml` 只啟用要測的 Mod 與其相依，並沿用使用者現有的遊戲版本與已知 DLC。
- Mods 目錄下建立臨時連結指向工作區，不複製檔案，所以改動立即生效。Windows 用 junction（不需要管理員權限），macOS 與 Linux 用 symbolic link。
- `run_test_cycle` 預設加上 `-NoWindow -NoCrashDialog`（RimWorld 1.7），不顯示遊戲視窗但照常渲染，所以可以截圖；Bridge 照常回報狀態與錯誤。要看到視窗時傳 `no_window=false`。
- 預設靜音：隔離場次的 `Prefs.xml` 複本會把所有音量設為 0（不影響你自己的檔案）。需要已存在 `Prefs.xml`，沒有時遊戲用預設音量。要聽聲音時傳 `mute=false`。
- 有不是 `run_test_cycle` 開的 RimWorld 在執行時拒絕開始測試——那會干擾使用者自己的存檔。
- 多個測試場次可以同時進行（不同 agent 或不同 MCP client）。每個場次的狀態、診斷與遊戲狀態都以 `run_id` 分開保存。新啟動的遊戲會清空共用的 `Player.log`，所以 Bridge 載入後會把自己遊戲的 log 換到場次存檔目錄底下的 `Player.log`；新場次因此會等到所有進行中的遊戲都換好 log 才啟動（最多約 40 秒）。Bridge 不可用的場次會一直寫共用的 log，它停止前其他場次無法啟動。同一個 packageId 不能同時從兩個不同的資料夾測試。
- 停止場次會移除它的連結（其他進行中場次還在用的保留）、清理暫存存檔，沒有其他場次在跑時才終止 daemon；**連結的移除永遠不會遞迴進目標，使用者的 Mod 原始碼不受影響**。

### 測試期間 agent 看得到什麼

Bridge 是一個很小的 Harmony Mod，只在場次 token 存在時啟用。它透過 loopback 推送兩種資料：

- **診斷**：每一則 `Log.Error`／`Log.Warning`，去重並累計次數，與 `Player.log` 合併。
- **遊戲狀態**（約每秒一次，無變化時每 5 秒心跳）：`program_state`、地圖是否載入、tick、是否暫停、時間流速、是否有長時間載入進行中、開啟的視窗型別（出現 `Dialog_*` 通常代表有東西擋住流程）、殖民者人數、遊戲版本。`test_status` 回傳最新一筆與它的存活時間。

不提供截圖：coding agent 通常自帶螢幕擷取工具，本伺服器只做 agent 自己做不到的事。

## 與類似專案的對比

RimWorld 的 AI 輔助 modding 工具有好幾個，各自占據不同的位置。下表內容取自各專案 2026 年 9 月時的 README 與 repository，只列出來源有明說的項目。

| | rimworld-mod-mcp | [Modmixer](https://github.com/lebek/modmixer) | [RimSage](https://github.com/realloon/RimSage) | [RimBridgeServer](https://github.com/pardeike/RimBridgeServer) | [RiMCP_hybrid](https://github.com/h7lu/RiMCP_hybrid) |
| --- | --- | --- | --- | --- | --- |
| 型態 | MCP server（單一 dotnet tool／執行檔），搭配你自己的 agent | Electron 桌面 app，內建 agent，自備模型 API key | MCP server（Bun + ripgrep）；有 mcp.rimsage.com 託管服務，也可自架 | 遊戲內 Mod，對外暴露工具橋接；經 [GABS](https://github.com/pardeike/GABS) 或直接連線使用 | MCP server（C#，Lucene + 向量 + 圖 RAG） |
| 遊戲 API 研究 | IL 中繼資料符號索引，數秒完成；按需反編譯單一成員；全文原始碼在背景建立 | 首次啟動時用內附的 `ilspycmd` 反編譯全部組件後索引 | 有，但要你自己先反編譯（`import-csharp` 吃的是反編譯後的原始碼目錄） | 無 | 有；建索引需要嵌入模型（本機或遠端 API） |
| Def XML 搜尋 | 有，含交叉引用查詢（`find_def_usages`） | 有 | 有（`search_defs`、`get_def_details`） | 無 | 有 |
| 已安裝的 Mod | 列出、反編譯並搜尋其他 Mod 的組件 | — | 無 | 在執行中的遊戲裡列出 Mod、讀寫 Mod 設定與載入順序 | 無 |
| 建置 | 無（由 agent 自己執行 `dotnet build`） | 有（agent 編輯並建置） | 無 | 無 | 無 |
| 測試啟動 | 隔離存檔目錄、自產 `ModsConfig.xml`、junction／symlink 指向工作區 | 安裝 Mod 後啟動遊戲；Bridge Mod 監看錯誤 | 無 | 經 GABS 啟動 debug 遊戲或載入存檔 | 無 |
| 遊戲內回饋 | 錯誤／警告 + 遊戲狀態（場景、地圖、tick、暫停、開啟的對話框） | 經其 Bridge Mod 回報錯誤 | — | 完整即時狀態、語意化 UI 佈局、截圖、debug action、Lua 腳本 | — |
| Steam Workshop | 刻意不做 | 內建發佈 | — | — | — |
| 網路 | 本機（僅限 loopback；首次建置 Bridge 可能需還原 NuGet 套件） | 模型供應商 API、Workshop 上傳；內含 `@sentry/electron` | 託管模式會把查詢送到 rimsage.com；自架模式在本機 | 本機 | 本機，除非使用遠端嵌入 API |
| 支援遊戲 | RimWorld | RimWorld、Minecraft | RimWorld | RimWorld | RimWorld |
| 授權 | MIT | MIT | MIT | MIT | MIT |

本專案的位置：

- **對 Modmixer**：整體迴圈相同（研究 → 建置 → 啟動 → 讀錯誤），但形式是給你既有 coding agent（Claude Code、Codex 等）用的無介面 MCP server，而不是有自己聊天視窗的桌面 app。沒有 Workshop 發佈，也沒有美術／音效管線。索引分層，第一次查詢後數秒內符號查詢就能用，不必等整套反編譯完成。
- **對 RimSage／RiMCP_hybrid**：那兩個只做研究。本伺服器另外幫你反編譯與測試；RiMCP_hybrid 的語意檢索可能找到字面／regex 搜尋漏掉的概念相關程式碼。
- **對 RimBridgeServer**：互補而非競爭。RimBridgeServer 讓 agent 深度操控執行中的遊戲（UI、截圖、debug action）；本專案的 Bridge 只回報診斷與粗略的遊戲狀態。需要遊戲內互動時用 RimBridgeServer，外圍的 API 研究、建置與隔離啟動用本伺服器。

## 安全與隱私

- 除了伺服器自己的索引與資料目錄，唯一會寫入檔案的工具是 `run_test_cycle`：它把呼叫時指定的 Mod 目錄連結進遊戲的 `Mods` 資料夾，並使用獨立的暫存存檔目錄。本工具不設路徑白名單，請依賴 MCP client 的工具權限確認。
- 本工具無任何外部網路連線（僅在首次建置 Bridge 時 dotnet 可能自 NuGet 還原套件）。遊戲檔案、反編譯結果、符號索引與診斷紀錄皆完整保留在本機。
- Bridge 只在 `RIMWORLD_MOD_MCP_BRIDGE_TOKEN` 存在時啟用，且只連 `127.0.0.1`。每個測試場次使用一次性 token；token 不會被寫入診斷紀錄，也不會出現在工具回應中。
- 破壞性操作（`stop_test`）需要明確的 `confirm: true`。

## 環境變數

| 變數 | 用途 |
| --- | --- |
| `RIMWORLD_MOD_MCP_GAME_PATH` | 覆寫 RimWorld 安裝路徑的偵測結果。 |
| `RIMWORLD_MOD_MCP_PLAYER_LOG` | 覆寫 `Player.log` 的位置。 |
| `RIMWORLD_MOD_MCP_BRIDGE_PORT` | 診斷 daemon 的 loopback 埠，預設 49460。 |
| `RIMWORLD_MOD_MCP_PERF_MARKERS` | 額外的效能標記，以 `\|` 分隔。內容含 `[perf]` 或任一額外標記的 `Log.Message` 會被收成 `performance` 診斷（用 `list_test_diagnostics(type=performance)` 查詢）。 |
| `RIMWORLD_MOD_MCP_LOG_LEVEL` | 伺服器 stderr 日誌的最低層級（`Trace`、`Debug`、`Information`、`Warning`、`Error`、`Critical`、`None`；預設 `Warning`）。 |
| `RIMWORLD_MANAGED_DIR` | 存放遊戲組件（`Assembly-CSharp.dll` 與 `UnityStubs.dll`）的目錄路徑。Bridge 建置與傳統 Mod 專案建置時由本工具自動注入；亦可在手動命令列建置時自行指定。 |

## 開發

```bash
dotnet build RimWorldModMcp.slnx
dotnet test RimWorldModMcp.slnx
```

CI 在 Windows、macOS 與 Ubuntu 上執行平台契約測試——junction 的行為與程序存活語意在各平台不同，只在一個平台驗證等於失去防護。

開發用的子指令（不在工具清單裡，方便排查）：

```bash
dotnet run --project src/RimWorldModMcp.Server -- detect      # 顯示偵測到的路徑
```

## 授權

MIT，見 [LICENSE](LICENSE)。
