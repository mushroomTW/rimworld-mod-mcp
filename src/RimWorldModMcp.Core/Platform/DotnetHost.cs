using System.Diagnostics;
using System.Text;

namespace RimWorldModMcp.Core.Platform;

/// <summary>
/// 解析 dotnet 主機的絕對路徑。
///
/// <para>
/// Windows 的 CreateProcess 搜尋順序包含「呼叫行程的目前目錄」，而本工具以
/// dotnet tool 安裝時，目前目錄常常是使用者的 Mod 資料夾——以裸名 "dotnet"
/// 啟動可能執行到那裡的同名檔案。
/// </para>
/// </summary>
public static class DotnetHost
{
    private const string DotnetName = "dotnet";

    public static string Executable()
    {
        var hostPath = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");

        if (!string.IsNullOrWhiteSpace(hostPath) && File.Exists(hostPath))
        {
            return hostPath;
        }

        // 本工具自己就是 dotnet 程式，宿主通常是 dotnet.exe 本體。
        var processPath = Environment.ProcessPath;

        if (processPath is not null &&
            Path.GetFileNameWithoutExtension(processPath).Equals(DotnetName, StringComparison.OrdinalIgnoreCase))
        {
            return processPath;
        }

        // 單一執行檔或全域 tool apphost 下 ProcessPath 不是 dotnet：顯式從 PATH（排除相對／空目錄）與標準安裝位置尋找絕對路徑，
        // 避免 Windows CreateProcess 優先搜尋呼叫行程的目前目錄（CWD 劫持）。
        var fileName = OperatingSystem.IsWindows() ? "dotnet.exe" : DotnetName;

        foreach (var dir in CandidateDotnetDirectories())
        {
            var candidate = Path.Combine(dir, fileName);

            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return DotnetName;
    }

    private static IEnumerable<string> CandidateDotnetDirectories()
    {
        var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");

        if (!string.IsNullOrWhiteSpace(dotnetRoot) && Path.IsPathFullyQualified(dotnetRoot))
        {
            yield return dotnetRoot;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");

        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (var raw in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var entry = raw.Trim().Trim('"');

                if (entry.Length > 0 && Path.IsPathFullyQualified(entry))
                {
                    yield return entry;
                }
            }
        }

        if (OperatingSystem.IsWindows())
        {
            var programFiles = Environment.GetEnvironmentVariable("ProgramFiles");

            if (!string.IsNullOrWhiteSpace(programFiles))
            {
                yield return Path.Combine(programFiles, DotnetName);
            }
        }
        else
        {
            yield return "/usr/local/share/dotnet";
            yield return "/usr/share/dotnet";
        }
    }

    /// <summary>建置結果與標準輸出。</summary>
    public sealed record BuildExecution(bool Success, string Stdout, string Stderr, int ExitCode)
    {
        public string CombinedOutput
        {
            get
            {
                if (string.IsNullOrEmpty(Stdout))
                {
                    return Stderr;
                }

                if (string.IsNullOrEmpty(Stderr))
                {
                    return Stdout;
                }

                return Stdout + Environment.NewLine + Stderr;
            }
        }
    }

    /// <summary>
    /// 執行 dotnet build，包含雙管線平行讀取與逾時安全終止。
    /// </summary>
    public static BuildExecution RunBuild(
        string project,
        string? workingDirectory = null,
        string? managedDirectory = null,
        IEnumerable<string>? extraArgs = null,
        TimeSpan? timeout = null)
    {
        var timeoutValue = timeout ?? TimeSpan.FromMinutes(10);
        var startInfo = new ProcessStartInfo(Executable())
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // dotnet build 一律輸出 UTF-8；不指定的話會用主控台字碼頁解碼（如 cp950），中文全變亂碼。
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        // 診斷訊息是給 agent 讀的，固定用英文，不隨系統語系變動。
        startInfo.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        // 避免 MSBuild server / 背景 worker 繼承 stdout/stderr 管線導致結束後等待 EOF 卡死。
        startInfo.Environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";

        if (workingDirectory is not null)
        {
            startInfo.WorkingDirectory = workingDirectory;
        }

        startInfo.ArgumentList.Add("build");
        startInfo.ArgumentList.Add(project);
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("Release");
        startInfo.ArgumentList.Add("--nologo");
        startInfo.ArgumentList.Add("-nodeReuse:false");

        if (extraArgs is not null)
        {
            foreach (var arg in extraArgs)
            {
                startInfo.ArgumentList.Add(arg);
            }
        }

        if (managedDirectory is not null)
        {
            startInfo.Environment[Paths.EnvironmentVariables.ManagedDir] = managedDirectory;
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start dotnet build.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        if (!process.WaitForExit(timeoutValue))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // 行程剛好自行結束或無權限殺除，不影響逾時判定
            }

            var duration = timeoutValue.TotalMinutes >= 1
                ? $"{timeoutValue.TotalMinutes:0} minutes"
                : $"{Math.Max(1, (int)Math.Ceiling(timeoutValue.TotalSeconds))} seconds";
            throw new TimeoutException($"dotnet build did not finish within {duration} and was terminated.");
        }

        // 若仍有子行程繼承管線未關，有限度等待排空以免永久卡死。
        var drain = Task.WhenAll(stdoutTask, stderrTask);
        drain.Wait(TimeSpan.FromSeconds(5));

        var stdout = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : string.Empty;
        var stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : string.Empty;

        return new BuildExecution(process.ExitCode == 0, stdout, stderr, process.ExitCode);
    }
}
