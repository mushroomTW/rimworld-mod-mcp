using System.Reflection;
using System.Text;
using System.Xml.Linq;
using RimWorldModMcp.Core.Paths;
using RimWorldModMcp.Core.Platform;

namespace RimWorldModMcp.Diagnostics;

/// <summary>準備完成的隔離環境。</summary>
public sealed record PreparedEnvironment(
    string SaveData,
    IReadOnlyList<TestLink> Links,
    IReadOnlyList<TestLink> CreatedLinks,
    IReadOnlyList<string> ActiveMods,
    BridgeState Bridge);

/// <summary>
/// 要帶進隔離環境的設定檔，以及其他啟用中 Mod 的資料夾名
/// （它們的 ModSettings 不改名，見 <see cref="TestEnvironmentPreparer.SeedFileName"/>）。
/// </summary>
public sealed record SeedConfigFiles(
    IReadOnlyList<string> Files,
    IReadOnlyCollection<string> OtherModFolders);

/// <summary>佈置測試場次隔離環境的請求參數。</summary>
public sealed record PrepareEnvironmentRequest(
    string RunId,
    string ModPath,
    string PackageId,
    RimWorldPaths Paths,
    IReadOnlyList<string> OrderedActiveMods,
    string Token,
    string TokenFile,
    SeedConfigFiles SeedConfig,
    IReadOnlyCollection<string> LiveSaveData,
    bool Mute = true);

/// <summary>
/// 隔離環境的準備與清理：暫存存檔目錄、Mods 目錄下的臨時連結、
/// 自產的 ModsConfig.xml、Prefs 複製、Bridge 建置與連結、bridge token。
///
/// <para>
/// 從 <see cref="TestCycleService"/> 拆出來的第二塊：所有「在檔案系統上
/// 佈置與拆除隔離環境」的操作集中在這裡，行程生命週期歸
/// <see cref="GameLauncher"/>，協調歸 TestCycleService。
/// </para>
/// </summary>
public sealed class TestEnvironmentPreparer(
    StoreDirectories store,
    BridgeBuilder bridgeBuilder)
{
    public const string BridgePackageId = "rimworldmodmcp.bridge";

    /// <summary>
    /// 佈置一次測試場次的隔離環境。中途失敗會先拆掉已建立的連結與 token
    /// 再重拋——呼叫端拿不到部分建立的連結清單，回滾必須發生在這裡。
    /// </summary>
    /// <summary>
    /// 在取得 <c>test</c> 跨行程鎖之前預先確認 Bridge 已建置。
    /// 建置由 <see cref="BridgeBuilder"/> 自身的鎖保護，避免首次 <c>dotnet build</c> 長時間佔住 <c>test</c> 鎖。
    /// </summary>
    public void PrebuildBridge()
    {
        var bridgeSource = BridgeDirectory();

        if (bridgeSource is not null)
        {
            _ = bridgeBuilder.Ensure(bridgeSource);
        }
    }

    public PreparedEnvironment Prepare(PrepareEnvironmentRequest request)
    {
        // usedLinks 是本場次用到的全部連結；createdLinks 只含這次新建的。
        // 同一個目標的連結可能是其他進行中場次建的（共用的 Bridge、同一個 Mod），
        // 回滾只能拆自己建的，否則會拆掉別場正在用的連結。
        var usedLinks = new List<TestLink>();
        var createdLinks = new List<TestLink>();

        void Link(string linkPath, string target)
        {
            var existed = DirectoryLink.IsOwnedLink(linkPath, target);

            if (!existed && DirectoryLink.HasOwnedPrefix(linkPath) && Directory.Exists(linkPath))
            {
                // 已結束場次的連結在啟動前就清掉了，留下來的是進行中場次在用的。
                throw new InvalidOperationException(
                    $"{linkPath} already links to another folder: a running test session is testing the same mod from a different path. "
                    + "RimWorld loads only one mod per packageId; stop that session first.");
            }

            DirectoryLink.EnsureLink(linkPath, target);
            usedLinks.Add(new TestLink(linkPath, target));

            if (!existed)
            {
                createdLinks.Add(new TestLink(linkPath, target));
            }
        }

        string? saveData = null;

        try
        {
            CleanupOldSaveData(request.LiveSaveData);

            saveData = Path.Combine(store.TestSaveDataDirectory, request.RunId);
            var configDirectory = Path.Combine(saveData, "Config");
            Directory.CreateDirectory(configDirectory);

            var testFolderName = ResolveTestFolderName(request.ModPath, request.PackageId, request.Paths.ModsDir!, Link);
            var activeMods = request.OrderedActiveMods.ToList();
            var bridgeState = PrepareBridge(request.Paths.ModsDir!, activeMods, Link);

            WriteModsConfig(configDirectory, request.Paths.ModsConfig, activeMods, GameVersion.ReadFull(request.Paths.InstallRoot));
            CopyPrefs(configDirectory, request.Paths.PrefsXml);
            SeedConfig(configDirectory, request.SeedConfig, testFolderName);
            ApplyTestPrefs(configDirectory, request.Mute);
            WriteBridgeToken(request.TokenFile, request.Token);

            return new PreparedEnvironment(saveData, usedLinks, createdLinks, activeMods, bridgeState);
        }
        catch
        {
            // 佈置到一半失敗：使用者的 Mods 目錄不能留下指向工作區的孤兒連結，暫存存檔目錄也一併清理。
            RemoveLinks(createdLinks);
            DeleteBridgeToken(request.TokenFile);
            if (saveData is not null)
            {
                TryDeleteDirectory(saveData);
            }
            throw;
        }
    }

    private static string ResolveTestFolderName(
        string modPath,
        string packageId,
        string modsDir,
        Action<string, string> link)
    {
        if (IsDirectlyUnderModsDirectory(modPath, modsDir))
        {
            // 受測 Mod 本來就住在 Mods/ 底下，RimWorld 自己會掃到它；再建一個連結
            // 就是兩份同 packageId，遊戲端 ModLister 會直接報 Log.Error。
            return Path.GetFileName(Path.TrimEndingDirectorySeparator(modPath));
        }

        ValidatePackageIdForPath(packageId);
        var testFolderName = DirectoryLink.LinkPrefix + "Test-" + packageId;
        var testLink = Path.GetFullPath(Path.Combine(modsDir, testFolderName));

        if (!PathText.IsDirectChildOf(testLink, modsDir))
        {
            throw new ArgumentException($"Invalid packageId for test link: {packageId}", nameof(packageId));
        }

        // 另一個進行中的場次從別的路徑測同一個 packageId 時，EnsureLink 會拒絕覆寫它的連結。
        link(testLink, modPath);
        return testFolderName;
    }

    private BridgeState PrepareBridge(
        string modsDir,
        List<string> activeMods,
        Action<string, string> link)
    {
        var bridgeSource = BridgeDirectory();
        if (bridgeSource is null)
        {
            return new BridgeState { State = "unavailable", Reason = "Bridge source directory not found." };
        }

        // Bridge 必須先有 DLL（預編譯或就地建置），否則 RimWorld 會載入一個沒有組件的空 Mod，
        // 診斷就只剩 Player.log 這一條路。
        var build = bridgeBuilder.Ensure(bridgeSource);

        if (build is not { Success: true, ModDirectory: not null })
        {
            // 不靜默降級：把原因寫進場次狀態，讓使用者知道為什麼只有 Player.log 診斷。
            return new BridgeState { State = "unavailable", Reason = build.Error };
        }

        link(Path.Combine(modsDir, DirectoryLink.LinkPrefix + "Bridge"), build.ModDirectory);
        activeMods.Add(BridgePackageId);
        return new BridgeState { State = "active", PackageId = BridgePackageId, Origin = build.Origin };
    }

    private static void ValidatePackageIdForPath(string packageId)
    {
        if (!PathText.IsSafePathSegment(packageId))
        {
            throw new ArgumentException($"Invalid packageId (must be a single safe path segment): {packageId}", nameof(packageId));
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 清理失敗不遮蔽原本的例外。
        }
    }

    /// <summary>移除一條連結。語意見 <see cref="DirectoryLink.RemoveLink"/>。</summary>
    public static LinkRemoval RemoveLink(TestLink link) => DirectoryLink.RemoveLink(link.Link, link.Target);

    /// <summary>
    /// 逐一移除，回傳**沒能移除**的連結。
    ///
    /// <para>
    /// 回傳值是必要的：換場次時舊場次的連結若清不掉（最常見原因是崩潰後殘留的
    /// 遊戲行程仍持有組件），把結果丟掉就等於那個連結從此沒人追蹤——它會永久留在
    /// 使用者的 Mods 目錄，而 <c>stop_test</c> 不會再嘗試補清，也不會回報。
    /// 呼叫端必須把回傳值併進新場次的追蹤清單。
    /// </para>
    /// </summary>
    public static IReadOnlyList<TestLink> RemoveLinks(IEnumerable<TestLink> toRemove)
    {
        var remaining = new List<TestLink>();

        foreach (var link in toRemove)
        {
            if (RemoveLink(link) != LinkRemoval.Removed)
            {
                remaining.Add(link);
            }
        }

        return remaining;
    }

    /// <summary>寫入一次性 bridge token；在 Unix 上以 0600 原子建檔避免權限 TOCTOU 空窗。</summary>
    private static void WriteBridgeToken(string tokenFile, string token)
    {
        var directory = Path.GetDirectoryName(tokenFile);

        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);

            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // 不支援權限設定的檔案系統（如 FAT/WSL 掛載）略過。
                }
            }
        }

        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(tokenFile, token, new UTF8Encoding(false));
            return;
        }

        var options = new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        };

        using var writer = new StreamWriter(tokenFile, new UTF8Encoding(false), options);
        writer.Write(token);
    }

    /// <summary>
    /// 場次結束後 token 就該失效。留著它的話，任何讀得到這個檔的本機程序
    /// 都能在 daemon 存活期間持續灌入「診斷」——那些文字最終會進到
    /// LLM 呼叫端的 context，等於一條 prompt injection 投遞管道。
    /// </summary>
    public static void DeleteBridgeToken(string tokenFile)
    {
        try
        {
            File.Delete(tokenFile);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 刪不掉時，下一次 stop_test 或清理場次目錄時會再處理。
        }
    }

    /// <summary>找出 Bridge Mod 目錄：Release 單一執行檔優先用內嵌版，其次執行檔旁，最後開發模式往上找 repo 根目錄。</summary>
    private string? BridgeDirectory()
    {
        var entry = Assembly.GetEntryAssembly();

        // Release 發佈的單一執行檔已內嵌 Bridge：優先使用內嵌版，避免沿祖先目錄往上走時誤載入外部 bridge/。
        if (EmbeddedBridge.HasResources(entry)
            && EmbeddedBridge.Extract(entry, Path.Combine(store.CacheHome, "bridge-embedded")) is { } embedded)
        {
            return embedded;
        }

        var candidate = Path.Combine(AppContext.BaseDirectory, "bridge");

        if (File.Exists(Path.Combine(candidate, "About", "About.xml")))
        {
            return candidate;
        }

        // 開發時執行檔在 bin/Debug/net10.0 底下，往上找到含解決方案檔的 repo 根目錄。
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null)
        {
            var bridge = Path.Combine(directory.FullName, "bridge");

            if (File.Exists(Path.Combine(bridge, "About", "About.xml"))
                && File.Exists(Path.Combine(directory.FullName, "RimWorldModMcp.slnx")))
            {
                return bridge;
            }

            directory = directory.Parent;
        }

        return null;
    }

    internal static void WriteModsConfig(string configDirectory, string? existingConfig, IReadOnlyList<string> activeMods, string? installedVersion)
    {
        var (existingVersion, knownExpansions) = ReadConfigValues(existingConfig);

        // 安裝目錄的版本優先：使用者的設定檔可能還停在舊版號（升級遊戲後尚未正常開過一次），
        // 遊戲讀到不符的版本會判定為舊資料並重置啟用清單，只剩 Core 與 DLC。
        var version = installedVersion ?? existingVersion ?? GameVersion.Fallback;

        var document = new XElement("ModsConfigData",
            new XElement("version", version),
            new XElement("activeMods", activeMods.Select(id => new XElement("li", id))),
            new XElement("knownExpansions", knownExpansions.Select(id => new XElement("li", id))));

        File.WriteAllText(
            Path.Combine(configDirectory, "ModsConfig.xml"),
            document.ToString(SaveOptions.None),
            new UTF8Encoding(false));
    }

    /// <summary>
    /// 沿用使用者現有設定的已知 DLC，避免遊戲把 DLC 當成新安裝；
    /// 同時回傳其中的版本號（沒有或讀不到時為 null），僅在讀不到安裝版本時才會用到。
    /// </summary>
    private static (string? Version, IReadOnlyList<string> KnownExpansions) ReadConfigValues(string? path)
    {
        if (path is null || !File.Exists(path))
        {
            return (null, []);
        }

        try
        {
            var root = XDocument.Load(path).Root;

            if (root is null)
            {
                return (null, []);
            }

            var version = root.Element("version")?.Value.Trim();

            var expansions = (root.Element("knownExpansions")?.Elements("li") ?? [])
                .Select(e => e.Value.Trim().ToLowerInvariant())
                .Where(v => v.Length > 0)
                .ToList();

            return (string.IsNullOrEmpty(version) ? null : version, expansions);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return (null, []);
        }
    }

    private static void CopyPrefs(string configDirectory, string? prefsPath)
    {
        if (prefsPath is null || !File.Exists(prefsPath))
        {
            return;
        }

        try
        {
            // 以位元組複製保留原始編碼與 BOM。
            File.WriteAllBytes(Path.Combine(configDirectory, "Prefs.xml"), File.ReadAllBytes(prefsPath));
        }
        catch (IOException)
        {
            // 沒有 Prefs.xml 也能跑，只是遊戲會用預設值。
        }
    }

    /// <summary>
    /// 把呼叫端指定的設定檔（通常是受測 Mod 的 ModSettings）複製進隔離環境的 Config 目錄。
    /// 只寫 ModsConfig.xml 的話，每場測試都是「全新安裝」的設定值，
    /// 依賴特定設定才會觸發的路徑永遠測不到。
    /// </summary>
    private static void SeedConfig(string configDirectory, SeedConfigFiles seedConfig, string testFolderName)
    {
        foreach (var source in seedConfig.Files)
        {
            var target = SeedFileName(Path.GetFileName(source), testFolderName, seedConfig.OtherModFolders);

            if (string.Equals(target, "ModsConfig.xml", StringComparison.OrdinalIgnoreCase))
            {
                // 啟用清單是隔離的核心，讓它被覆寫就等於沒隔離。
                throw new InvalidOperationException($"seed_config must not overwrite ModsConfig.xml: {source}");
            }

            var destination = Path.GetFullPath(Path.Combine(configDirectory, target));

            if (!PathText.IsDirectChildOf(destination, configDirectory))
            {
                throw new InvalidOperationException($"seed_config target escapes Config directory: {target}");
            }

            File.Copy(source, destination, overwrite: true);
            ClearReadOnly(destination);
        }
    }

    private static void ClearReadOnly(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);

            if (attributes.HasFlag(FileAttributes.ReadOnly))
            {
                File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 無法調整屬性時交由後續存取處理。
        }
    }

    /// <summary>
    /// 測試場次一律全螢幕，<paramref name="mute"/> 為 true 時再加上靜音。放在 SeedConfig 之後，seed_config 帶進來的 Prefs.xml 也會被改到。
    /// 只動複本，使用者本人的 Prefs.xml 不受影響。沒有 Prefs.xml 時兩者都不套用（原因見下方），遊戲用預設值。
    /// </summary>
    internal static void ApplyTestPrefs(string configDirectory, bool mute)
    {
        var prefs = Path.Combine(configDirectory, "Prefs.xml");

        if (!File.Exists(prefs))
        {
            // 沒有 Prefs.xml 可改時交給遊戲預設值，不憑空生一份——缺檔時遊戲會做
            // 首次啟動的初始化（系統語言、建議 UI 縮放），自己生一份會把它跳過。
            return;
        }

        try
        {
            var document = XDocument.Load(prefs);

            if (document.Root is { } root)
            {
                ApplyFullscreen(root);

                if (mute)
                {
                    ApplyMute(root);
                }

                // 和 RimWorld 自己的 Prefs.Save 用同一個 API，寫出的格式一致。
                ClearReadOnly(prefs);
                document.Save(prefs);
            }
        }
        catch (Exception e) when (e is System.Xml.XmlException or IOException or UnauthorizedAccessException)
        {
            // 壞掉或無法寫入的 Prefs.xml 交給遊戲自己處理。
        }
    }

    private static readonly string[] VolumePrefs = ["volumeMaster", "volumeGame", "volumeMusic", "volumeAmbient", "volumeUI"];

    /// <summary>
    /// fullscreen=True 在 Unity 2022 走 FullScreenWindow：無邊框、不論 Prefs 的解析度
    /// 是多少都填滿螢幕（解析度不同時縮放），所以不必知道使用者的螢幕尺寸。
    /// 不用 -popupwindow：那種視窗的大小就是 Prefs 的解析度，和螢幕不符時填不滿；
    /// Unity 在 macOS 也不支援它。
    /// </summary>
    public static void ApplyFullscreen(XElement prefs) => prefs.SetElementValue("fullscreen", "True");

    /// <summary>
    /// 測試場次一律靜音：把總音量與各類音量（遊戲音效、音樂、環境音、介面音）設為 0。
    /// 同樣只動複本，使用者本人的音量設定不受影響。
    /// </summary>
    public static void ApplyMute(XElement prefs)
    {
        foreach (var name in VolumePrefs)
        {
            prefs.SetElementValue(name, "0");
        }
    }

    /// <summary>
    /// RimWorld 以 Mod_＜Mod 資料夾名＞_＜Mod 類別名＞.xml 讀取 ModSettings，
    /// 而測試場次裡受測 Mod 的資料夾名是臨時連結名——從使用者正式環境複製來的
    /// 設定檔若不改名，遊戲會當作沒有設定。類別名取最後一個底線之後的部分。
    /// 資料夾段落是其他啟用中 Mod（附屬 Mod、相依）的資料夾名時保持原名——
    /// 它們在測試場次裡沿用原本的資料夾，改名反而讓它們讀不到設定。
    /// </summary>
    public static string SeedFileName(string fileName, string testFolderName, IReadOnlyCollection<string> otherModFolders)
    {
        const string prefix = "Mod_";

        if (!fileName.StartsWith(prefix, StringComparison.Ordinal)
            || !fileName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
        {
            return fileName;
        }

        var stem = fileName[prefix.Length..^4];
        var split = stem.LastIndexOf('_');

        if (split <= 0 || split == stem.Length - 1)
        {
            return fileName;
        }

        var folder = stem[..split];

        // 同時支援類別名本身含底線的附屬 Mod（例如 Mod_<OtherFolder>_My_Settings.xml）。
        if (otherModFolders.Any(other =>
                string.Equals(other, folder, PathText.Comparison)
                || (other.Length > 0 && stem.StartsWith(other + "_", PathText.Comparison))))
        {
            return fileName;
        }

        return $"{prefix}{testFolderName}_{stem[(split + 1)..]}.xml";
    }

    /// <summary>
    /// 受測 Mod 是否直接位於 Mods 目錄下（父目錄就是 Mods）。
    /// 子目錄、Workshop 或其他地方都不算；大小寫依 <see cref="PathText.Comparison"/>，尾斜線忽略。
    /// </summary>
    public static bool IsDirectlyUnderModsDirectory(string modPath, string modsDir)
    {
        var mod = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modPath));
        var mods = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modsDir));
        var parent = Path.GetDirectoryName(mod);

        return parent is not null && string.Equals(parent, mods, PathText.Comparison);
    }

    /// <summary>清掉先前場次留下的暫存存檔目錄，避免無限累積。進行中場次的目錄不能碰。</summary>
    private void CleanupOldSaveData(IReadOnlyCollection<string> liveSaveData)
    {
        var root = store.TestSaveDataDirectory;

        if (!Directory.Exists(root))
        {
            return;
        }

        var live = new HashSet<string>(
            liveSaveData.Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))),
            StringComparer.FromComparison(PathText.Comparison));

        foreach (var directory in Directory.GetDirectories(root))
        {
            if (live.Contains(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory))))
            {
                continue;
            }

            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 還被佔用（或含唯讀檔）的就留著，下次再清；不能因此讓新場次啟動失敗。
            }
        }
    }
}
