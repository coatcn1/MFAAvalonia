using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Reflection;
using System.Text;
using System.Text.Json;
using MFAAvalonia.Helper;

public class Program
{
    private const int InitDelay = 2500;
    static StringBuilder LogBuilder = new();
    private static string? LogDirectoryOverride;
    internal static Action<string, string, double?>? ReportProgress;
    internal static string? FailureMessage;
    private static int CopiedFiles;
    private static int TotalFiles;
    private static long LastProgressTick;
    internal static string GetLogDirectory() => LogDirectoryOverride ?? Path.Combine(AppContext.BaseDirectory, "logs");
    static void SaveLog()
    {
        try
        {
            var logDir = LogDirectoryOverride ?? Path.Combine(AppContext.BaseDirectory, "logs");
            // 检查目录是否可写
            if (!Directory.Exists(logDir))
            {
                Directory.CreateDirectory(logDir);
            }
            // 测试文件写入权限
            var testFile = Path.Combine(logDir, ".test");
            File.WriteAllText(testFile, "test");
            File.Delete(testFile);

            // 真正写入日志
            File.WriteAllText(Path.Combine(logDir, "updater_log.txt"), LogBuilder.ToString());
        }
        catch (Exception ex)
        {
            Console.WriteLine($"日志保存失败: {ex.Message}");
        }
    }

    static Version GetCurrentVersion()
    {
        return Assembly.GetExecutingAssembly().GetName().Version ?? new Version("1.0.8.0");
    }

    [STAThread]
    static void Main(string[] args)
    {
        var headless = args.Contains("--no-progress", StringComparer.OrdinalIgnoreCase);
        args = args.Where(arg => !arg.Equals("--no-progress", StringComparison.OrdinalIgnoreCase)).ToArray();
        // 必须先于进度窗口和更新线程执行，外部更新器也不能覆盖开发安装。
        if (RejectDevelopmentUpdate(args))
            return;
        if (OperatingSystem.IsWindows() && args.FirstOrDefault() == "--apply-package" && !headless)
        {
            var themeIndex = Array.FindIndex(args, arg => arg.Equals("--theme", StringComparison.OrdinalIgnoreCase));
            var theme = themeIndex >= 0 && themeIndex + 1 < args.Length ? args[themeIndex + 1] : "Light";
            UpdaterApplication.Run(() => RunUpdate(args), theme);
            return;
        }
        RunUpdate(args);
    }

    private static void RunUpdate(string[] args)
    {
        try
        {
            Directory.SetCurrentDirectory(AppContext.BaseDirectory);
            Version version = GetCurrentVersion();
            if (args.Length > 0 && args[0].Equals("--version", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine(version); // 直接输出（不写入日志，便于外部程序解析）
                return;
            }
            Log("MFAUpdater Version: v" + version);
            Log("Command Line Arguments: " + string.Join(", ", args));

            // 无参数运行时，检查临时目录并执行自动更新
            if (args.Length == 0)
            {
                HandleAutoUpdate();
                return;
            }

            if (args[0].Equals("--apply-package", StringComparison.OrdinalIgnoreCase))
            {
                HandlePortablePackageUpdate(args);
                return;
            }

            ValidateArguments(args);
            int mainProcessId = ParseMainProcessId(args);
            WaitForMainProcessExit(mainProcessId);
            HandleFileOperations(args);
        }
        catch (Exception ex)
        {
            Log($"更新过程发生错误: {ex.Message}");
            Environment.ExitCode = 1;
            FailureMessage = ex.Message;
            SaveLog();
        }
        finally
        {
            SaveLog();
        }
    }

    private static bool RejectDevelopmentUpdate(string[] args)
    {
        if (args.FirstOrDefault()?.Equals("--version", StringComparison.OrdinalIgnoreCase) == true)
            return false;

        var blocked = DevelopmentUpdatePolicy.IsDevelopmentBuild;
        var targetIndex = Array.FindLastIndex(args, arg => arg.Equals("--target", StringComparison.OrdinalIgnoreCase));
        var target = targetIndex >= 0 && targetIndex + 1 < args.Length
            ? args[targetIndex + 1]
            : args.Length >= 2 && !args[0].StartsWith("--", StringComparison.Ordinal) ? args[1] : null;
        if (!blocked && target != null)
        {
            try
            {
                // 与旧入口的引号处理及程序目录相对路径语义保持一致。
                target = target.Replace("\\\"", "\"").Replace("\"", "");
                blocked = DevelopmentUpdatePolicy.IsProtectedUpdateTarget(Path.GetFullPath(target, AppContext.BaseDirectory));
            }
            catch (ArgumentException) { }
            catch (NotSupportedException) { }
        }
        if (!blocked)
            return false;

        FailureMessage = DevelopmentUpdatePolicy.DevelopmentMessage;
        Console.Error.WriteLine(FailureMessage);
        Environment.ExitCode = 1;
        return true;
    }

    private static void HandlePortablePackageUpdate(string[] args)
    {
        var options = ParsePortablePackageArguments(args);
        var source = Path.GetFullPath(options["--apply-package"]);
        var target = Path.GetFullPath(options["--target"]);
        if (DevelopmentUpdatePolicy.IsProtectedUpdateTarget(target))
            throw new InvalidOperationException(DevelopmentUpdatePolicy.DevelopmentMessage);
        var launcher = options["--launcher"];
        var manifestName = options["--manifest"];
        if (!int.TryParse(options["--parent-pid"], out var parentPid) || parentPid <= 0)
            throw new ArgumentException("--parent-pid 必须是有效的进程 ID。");
        if (!Directory.Exists(source))
            throw new DirectoryNotFoundException($"更新包目录不存在: {source}");
        if (string.Equals(source.TrimEnd('\\', '/'), target.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("更新包目录不能与安装目录相同。");

        var manifestSource = Path.Combine(source, manifestName);
        var launcherSource = Path.Combine(source, launcher);
        if (!File.Exists(manifestSource))
            throw new FileNotFoundException("更新包缺少版本清单，已拒绝应用。", manifestSource);
        if (!File.Exists(launcherSource) && !File.Exists(Path.Combine(target, launcher)))
            throw new FileNotFoundException("更新包缺少启动器，已拒绝应用。", launcherSource);

        LogDirectoryOverride = Path.Combine(target, "logs");
        ReportProgress?.Invoke("正在更新 MaaBanGDream", "等待主程序正常退出", null);
        Log($"便携包源目录: {source}");
        Log($"便携包目标目录: {target}");
        WaitForMainProcessExitStrict(parentPid, TimeSpan.FromSeconds(60));

        Directory.CreateDirectory(target);
        TotalFiles = CountPortableFiles(source, target, manifestName);
        CopiedFiles = 0;
        ReportProgress?.Invoke("正在安装更新", "正在替换程序文件，用户配置和 Profile 将保留", 0);
        CopyPortablePackageContents(source, target, manifestName);
        HandleFileTransfer(manifestSource, Path.Combine(target, manifestName));
        Log($"版本清单已最后写入: {manifestName}");

        ReportProgress?.Invoke("更新已安装", "正在准备运行环境并重新启动", null);
        var launcherPath = Path.Combine(target, launcher);
        StartPortableLauncher(launcherPath, target);
        HandleDeleteDirectoryTransfer(source);
    }

    private static int CountPortableFiles(string source, string target, string manifestName)
    {
        var count = Directory.GetFiles(source).Count(file => !Path.GetFileName(file).Equals(manifestName, StringComparison.OrdinalIgnoreCase));
        foreach (var directory in Directory.GetDirectories(source))
        {
            var name = Path.GetFileName(directory);
            if (PreservedTopLevelDirectories.Contains(name)
                || (name.Equals("runtime", StringComparison.OrdinalIgnoreCase)
                    && File.Exists(Path.Combine(target, "runtime", "python", "python.exe"))))
                continue;
            count += Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Length;
        }
        return count + 1;
    }

    private static Dictionary<string, string> ParsePortablePackageArguments(string[] args)
    {
        if (args.Length < 10 || args.Length % 2 != 0)
            throw new ArgumentException("便携包更新参数不完整。");
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < args.Length; index += 2)
        {
            var key = args[index];
            if (!key.StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"无效的更新参数: {key}");
            options[key] = args[index + 1];
        }
        foreach (var required in new[] { "--apply-package", "--target", "--parent-pid", "--launcher", "--manifest" })
        {
            if (!options.TryGetValue(required, out var value) || string.IsNullOrWhiteSpace(value))
                throw new ArgumentException($"缺少更新参数: {required}");
        }
        return options;
    }

    private static void WaitForMainProcessExitStrict(int processId, TimeSpan timeout)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            Log($"等待 MFA 正常退出 (PID: {processId})");
            if (!process.WaitForExit((int)timeout.TotalMilliseconds))
                throw new TimeoutException($"MFA 未在 {timeout.TotalSeconds:0} 秒内退出，已取消更新且不会强制结束进程。");
        }
        catch (ArgumentException)
        {
            Log("MFA 已退出，开始应用更新。");
        }
    }

    private static readonly HashSet<string> PreservedTopLevelDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "config",
        "profiles",
        "debug",
        "logs",
        "screencap",
        ".maabangdream-backup",
    };

    private static void CopyPortablePackageContents(string source, string target, string manifestName)
    {
        foreach (var sourceFile in Directory.GetFiles(source, "*", SearchOption.TopDirectoryOnly))
        {
            if (Path.GetFileName(sourceFile).Equals(manifestName, StringComparison.OrdinalIgnoreCase))
                continue;
            HandleFileTransfer(sourceFile, Path.Combine(target, Path.GetFileName(sourceFile)));
        }

        foreach (var sourceDirectory in Directory.GetDirectories(source, "*", SearchOption.TopDirectoryOnly))
        {
            var directoryName = Path.GetFileName(sourceDirectory);
            if (PreservedTopLevelDirectories.Contains(directoryName))
            {
                Log($"保留用户目录，跳过更新包中的同名目录: {directoryName}");
                continue;
            }
            if (directoryName.Equals("runtime", StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(target, "runtime", "python", "python.exe")))
            {
                Log("检测到现有 Python runtime，跳过更新包中的 runtime 目录。");
                continue;
            }
            CopyPortableDirectory(sourceDirectory, Path.Combine(target, directoryName));
        }
    }

    private static void CopyPortableDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var sourceFile in Directory.GetFiles(source, "*", SearchOption.TopDirectoryOnly))
            HandleFileTransfer(sourceFile, Path.Combine(target, Path.GetFileName(sourceFile)));
        foreach (var sourceDirectory in Directory.GetDirectories(source, "*", SearchOption.TopDirectoryOnly))
            CopyPortableDirectory(sourceDirectory, Path.Combine(target, Path.GetFileName(sourceDirectory)));
    }

    private static void StartPortableLauncher(string launcherPath, string workingDirectory)
    {
        if (!File.Exists(launcherPath))
            throw new FileNotFoundException("更新后的启动器不存在。", launcherPath);
        var restartScript = Path.Combine(workingDirectory, "scripts", "restart-release.ps1");
        // 后台 PowerShell 仍执行完整便携准备与目录改名，不能直接启动尚未修正路径的 EXE。
        if (OperatingSystem.IsWindows() && File.Exists(restartScript))
        {
            var hiddenStart = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"),
                WorkingDirectory = Path.GetTempPath(),
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            var resultPath = Path.Combine(Path.GetTempPath(), $"maabangdream-restart-{Guid.NewGuid():N}.json");
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", restartScript, "-ResultPath", resultPath })
                hiddenStart.ArgumentList.Add(argument);
            using var restart = Process.Start(hiddenStart) ?? throw new InvalidOperationException("无法启动便携准备脚本。");
            try
            {
                // 超时不杀进程，也不隐藏错误；准备脚本可能仍在进行首次运行库解压。
                if (!restart.WaitForExit(300000))
                    throw new TimeoutException("后台启动准备超过 5 分钟，请检查 logs/updater-launch.log。");
                // 回执缺失或损坏时也不能在日志收尾阶段重建已经消失的旧目录。
                if (!Directory.Exists(workingDirectory)) LogDirectoryOverride = null;
                if (File.Exists(resultPath))
                {
                    using var result = JsonDocument.Parse(File.ReadAllText(resultPath));
                    var reportedRoot = Path.GetFullPath(result.RootElement.GetProperty("install_root").GetString()!);
                    var parent = Path.GetDirectoryName(Path.GetFullPath(workingDirectory));
                    if (!string.Equals(Path.GetDirectoryName(reportedRoot), parent, StringComparison.OrdinalIgnoreCase)
                        || !Directory.Exists(reportedRoot))
                        throw new InvalidOperationException("便携启动回执的安装目录无效。");
                    LogDirectoryOverride = Path.Combine(reportedRoot, "logs");
                }
                if (restart.ExitCode != 0)
                    throw new InvalidOperationException("更新文件已安装，但重新启动失败，请检查 logs/updater-launch.log。");
            }
            finally
            {
                try { File.Delete(resultPath); }
                catch (Exception ex) { Log($"启动回执清理失败: {ex.Message}"); }
            }
            Log("更新后的便携准备脚本执行成功。");
            return;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = launcherPath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = RuntimeInformation.IsOSPlatform(OSPlatform.Windows),
            CreateNoWindow = !RuntimeInformation.IsOSPlatform(OSPlatform.Windows),
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("更新完成，但启动器启动失败。");
        Log($"更新后的启动器已启动 [PID: {process.Id}]");
    }


    private static void Log(object message)
    {
        string logEntry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}";
        Console.WriteLine(logEntry);
        LogBuilder.AppendLine(logEntry);
    }

    /// <summary>
    /// 处理无参数运行时的自动更新逻辑
    /// 检查 temp_res 或 temp_mfa 目录，找到里面的文件夹并将其内容复制到当前目录
    /// </summary>
    private static void HandleAutoUpdate()
    {
        Log("无参数运行，开始检查临时更新目录...");

        string baseDir = AppContext.BaseDirectory;
        string[] tempDirNames =
        {
            "temp_res",
            "temp_mfa"
        };

        foreach (string tempDirName in tempDirNames)
        {
            string tempDir = Path.Combine(baseDir, tempDirName);

            if (!Directory.Exists(tempDir))
            {
                Log($"目录不存在: {tempDir}");
                continue;
            }

            Log($"找到临时目录: {tempDir}");

            // 查找目录中的子文件夹（排除压缩包）
            var subDirectories = Directory.GetDirectories(tempDir);

            if (subDirectories.Length == 0)
            {
                Log($"临时目录 {tempDirName} 中没有子文件夹");
                continue;
            }

            //遍历所有子文件夹，将内容复制到当前目录
            foreach (string sourceDir in subDirectories)
            {
                Log($"找到更新源目录: {sourceDir}");

                try
                {
                    // 将子文件夹中的所有内容复制到当前目录
                    CopyDirectoryContents(sourceDir, baseDir);
                    Log($"已从 {sourceDir} 复制更新文件到 {baseDir}");
                }
                catch (Exception ex)
                {
                    Log($"复制更新文件失败: {ex.Message}");
                }
            }

            // 清理临时目录
            try
            {
                Directory.Delete(tempDir, true);
                Log($"已删除临时目录: {tempDir}");
            }
            catch (Exception ex)
            {
                Log($"删除临时目录失败: {ex.Message}");
            }
        }

        Log("自动更新检查完成");
    }

    /// <summary>
    /// 将源目录中的所有内容（文件和子目录）复制到目标目录，覆盖已存在的文件
    /// </summary>
    private static void CopyDirectoryContents(string sourceDir, string destDir)
    {
        // 复制所有文件
        foreach (string sourceFile in Directory.GetFiles(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            string fileName = Path.GetFileName(sourceFile);
            string destFile = Path.Combine(destDir, fileName);

            try
            {
                File.Copy(sourceFile, destFile, true);
                Log($"复制文件: {fileName}");
                SetUnixPermissions(destFile);
            }
            catch (Exception ex)
            {
                Log($"复制文件 {fileName} 失败: {ex.Message}");
            }
        }

        // 递归复制所有子目录
        foreach (string sourceSubDir in Directory.GetDirectories(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            string dirName = Path.GetFileName(sourceSubDir);
            string destSubDir = Path.Combine(destDir, dirName);

            try
            {
                // 确保目标子目录存在
                Directory.CreateDirectory(destSubDir);

                // 递归复制子目录内容
                CopyDirectoryContentsRecursive(sourceSubDir, destSubDir);
                Log($"复制目录: {dirName}");
            }
            catch (Exception ex)
            {
                Log($"复制目录 {dirName} 失败: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// 递归复制目录内容
    /// </summary>
    private static void CopyDirectoryContentsRecursive(string sourceDir, string destDir)
    {
        // 确保目标目录存在
        Directory.CreateDirectory(destDir);

        // 复制所有文件
        foreach (string sourceFile in Directory.GetFiles(sourceDir))
        {
            string fileName = Path.GetFileName(sourceFile);
            string destFile = Path.Combine(destDir, fileName);

            try
            {
                File.Copy(sourceFile, destFile, true);
                SetUnixPermissions(destFile);
            }
            catch (Exception ex)
            {
                Log($"复制文件 {fileName} 失败: {ex.Message}");
            }
        }

        // 递归复制子目录
        foreach (string sourceSubDir in Directory.GetDirectories(sourceDir))
        {
            string dirName = Path.GetFileName(sourceSubDir);
            string destSubDir = Path.Combine(destDir, dirName);
            CopyDirectoryContentsRecursive(sourceSubDir, destSubDir);
        }
    }

    /// <summary>
    /// 验证参数格式（兼容原有2-4个业务参数+1个PID参数）
    /// </summary>
    private static void ValidateArguments(string[] args)
    {
        if ((args.Length < 2 || args.Length > 4) && (args.Length < 3 || args.Length > 5))
        {
            Log("参数格式错误，正确用法:");
            Log("新格式（含主程序PID）: MFAUpdater [源路径] [目标路径] [原程序名(可选)] [新程序名(可选)] [主程序PID]");
            Log("老格式（固定延迟）: MFAUpdater [源路径] [目标路径] [程序名(可选)]");
            SaveLog();
            Environment.Exit(1);
        }
    }

    /// <summary>
    /// 解析最后一个参数作为主程序PID（处理引号转义）
    /// </summary>
    private static int ParseMainProcessId(string[] args)
    {
        // 判断是否包含PID参数（新格式：最后一个参数为数字）
        if (args.Length >= 3)
        {
            try
            {
                string lastArg = args[^1].Trim('"');
                if (int.TryParse(lastArg, out int pid))
                {
                    Log($"解析到主程序PID: {pid}");
                    return pid; // 返回有效PID
                }
                // 最后一个参数不是数字 → 视为老格式（无PID）
                Log("未检测到有效的PID参数，将使用固定延迟等待");
                return -1;
            }
            catch (Exception ex)
            {
                Log($"PID解析失败，将使用固定延迟等待: {ex.Message}");
                return -1;
            }
        }
        // 参数数量不足 → 老格式
        Log("未提供PID参数，将使用固定延迟等待");
        return -1;
    }

    /// <summary>
    /// 等待主程序完全退出后再执行文件操作
    /// </summary>
    private static void WaitForMainProcessExit(int mainProcessId)
    {
        if (mainProcessId != -1)
        {
            // 新逻辑：等待指定PID进程退出
            try
            {
                Log($"开始等待主程序退出 (PID: {mainProcessId})");
                var mainProcess = Process.GetProcessById(mainProcessId);

                if (mainProcess.HasExited)
                {
                    Log("主程序已退出");
                    return;
                }

                // 最多等待30秒
                // 循环检查，每500ms检查一次
                int timeoutChunks = 60; // 60 * 500ms = 30s
                for (int i = 0; i < timeoutChunks; i++)
                {
                    if (mainProcess.HasExited)
                    {
                        Log("主程序已成功退出");
                        return;
                    }
                    if (i % 2 == 0) // 每1秒记录一次
                        Log($"正在等待主程序退出... ({i / 2 + 1}s)");
                    Thread.Sleep(500);
                }

                // 尝试等待最后一次
                var exited = mainProcess.WaitForExit(1000);
                if (exited)
                {
                    Log("主程序已成功退出");
                }
                else
                {
                    Log("警告：主程序在30秒内未正常退出，尝试强制继续");
                    try
                    {
                         // 尝试杀掉进程
                         Log("尝试强制结束主进程...");
                         mainProcess.Kill();
                         mainProcess.WaitForExit(1000);
                         Log("主进程已强制结束");
                    }
                    catch(Exception killEx)
                    {
                        Log($"无法结束主进程: {killEx.Message}");
                    }
                }
            }
            catch (ArgumentException)
            {
                Log("主程序已退出（进程未找到）");
            }
            catch (Exception ex)
            {
                Log($"等待主程序退出时发生错误: {ex.Message}");
            }
        }
        else
        {
            // 老逻辑：固定延迟等待
            Log($"使用固定延迟等待 {InitDelay} 毫秒...");
            Thread.Sleep(InitDelay);
            Log("固定延迟等待结束");
        }
    }


    /// <summary>
    /// 处理文件复制、目录迁移等核心操作（排除PID参数）
    /// </summary>
    private static void HandleFileOperations(string[] args)
    {
        try
        {
            // 判断是否包含PID参数（影响业务参数索引）
            bool hasPid = args.Length >= 3 && int.TryParse(args[^1].Trim('"'), out _);
            int pidOffset = hasPid ? 1 : 0; // 有PID时业务参数少1个（最后一个是PID）

            // 解析源路径和目标路径（索引不受PID影响）
            string source = Path.GetFullPath(args[0].Replace("\\\"", "\"").Replace("\"", ""))
                .Replace('\\', Path.DirectorySeparatorChar);
            string dest = Path.GetFullPath(args[1].Replace("\\\"", "\"").Replace("\"", ""))
                .Replace('\\', Path.DirectorySeparatorChar);

            Log($"源路径: {source}");
            Log($"目标路径: {dest}");

            // 处理文件/目录迁移（逻辑不变）
            if (File.Exists(source))
            {
                HandleFileTransfer(source, dest);
            }
            else if (Directory.Exists(source))
            {
                HandleDirectoryTransfer(source, dest);
            }
            else
            {
                throw new FileNotFoundException($"源路径不存在: {source}");
            }

            // 处理程序重命名（有PID时参数索引+1）
            if (args.Length - pidOffset >= 4) // 原参数长度>=4（含oldName和newName）
            {
                string oldName = args[2].Replace("\\\"", "\"").Replace("\"", "");
                string newName = args[3 - pidOffset].Replace("\\\"", "\"").Replace("\"", ""); // 适配PID偏移
                HandleAppRename(dest, oldName, newName);
            }

            // 处理程序启动（有PID时参数索引+1）
            if (args.Length - pidOffset == 3) // 原参数长度==3（含启动程序名）
            {
                string appName = args[2 - pidOffset].Replace("\\\"", "\"").Replace("\"", ""); // 适配PID偏移
                StartCrossPlatformProcess(appName);
            }

            // 清理源目录
            HandleDeleteDirectoryTransfer(source);
        }
        catch (Exception ex)
        {
            HandlePlatformSpecificErrors(ex);
            Environment.Exit(ex.HResult);
        }
    }

    private static void HandleFileTransfer(string source, string dest)
    {
        int maxRetries = 5;
        for (int i = 0; i < maxRetries; i++)
        {
            try
            {
                Log($"复制文件: {source} -> {dest}");
                // 创建目标目录（如果不存在）
                var destDir = Path.GetDirectoryName(dest);
                if (destDir != null)
                    Directory.CreateDirectory(destDir);
                File.Copy(source, dest, true); // 覆盖已存在的文件
                SetUnixPermissions(dest);
                if (TotalFiles > 0)
                {
                    CopiedFiles++;
                    // 大包可能含数千文件，限制 UI 通知频率，避免进度回调挤满调度队列。
                    if (CopiedFiles == TotalFiles || Stopwatch.GetElapsedTime(LastProgressTick).TotalMilliseconds >= 100)
                    {
                        LastProgressTick = Stopwatch.GetTimestamp();
                        ReportProgress?.Invoke("正在安装更新", Path.GetFileName(dest), 100.0 * CopiedFiles / TotalFiles);
                    }
                }
                return; // 成功则返回
            }
            catch (IOException ioEx)
            {
                // 如果是文件占用导致的IO异常，等待后重试
                Log($"文件可能被占用，正在重试 ({i + 1}/{maxRetries}): {source} -> {dest}, 错误: {ioEx.Message}");
                Thread.Sleep(1000 * (i + 1)); // 递增等待时间
            }
            catch (Exception ex)
            {
                Log($"{source} 文件复制失败: {ex.Message}");
                if (i == maxRetries - 1) throw; // 最后一次尝试仍然失败，抛出异常
            }
        }
        
        // 如果重试多次后仍然失败
        string errorMsg = $"无法复制文件 {source} 到 {dest}，已重试 {maxRetries} 次。";
        Log(errorMsg);
        throw new Exception(errorMsg);
    }

    private static void HandleDirectoryTransfer(string source, string dest)
    {
        try
        {
            Log($"开始迁移目录: {source} -> {dest}");
            Directory.CreateDirectory(dest);

            // 递归创建子目录
            foreach (string sourceDir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            {
                string destDir = sourceDir.Replace(source, dest);
                Directory.CreateDirectory(destDir);
                Log($"创建子目录: {destDir}");
            }

            // 递归复制文件
            foreach (string sourceFile in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                string destFile = sourceFile.Replace(source, dest);
                HandleFileTransfer(sourceFile, destFile);
            }

            Log($"目录迁移完成: {dest}");
        }
        catch (Exception ex)
        {
            Log($"目录迁移失败: {ex.Message}");
            throw;
        }
    }

    private static void HandleDeleteDirectoryTransfer(string source)
    {
        try
        {
            if (Directory.Exists(source))
            {
                Directory.Delete(source, true);
                Log($"源目录已删除: {source}");
            }
            else if (File.Exists(source))
            {
                File.Delete(source);
                Log($"源文件已删除: {source}");
            }
        }
        catch (Exception ex)
        {
            Log($"源路径删除失败: {ex.Message}");
            // 非致命错误，不中断流程
        }
    }

    private static void HandleAppRename(string destDir, string oldName, string newName)
    {
        try
        {
            string oldPath = Path.Combine(destDir, oldName);
            string newPath = Path.Combine(destDir, newName);

            if (File.Exists(oldPath))
            {
                Log($"重命名程序: {oldPath} -> {newPath}");
                File.Move(oldPath, newPath, true);
                SetUnixPermissions(newPath);
                StartCrossPlatformProcess(newName);
            }
            else
            {
                Log($"待重命名的程序不存在: {oldPath}");
            }
        }
        catch (Exception ex)
        {
            Log($"程序重命名失败: {ex.Message}");
            throw;
        }
    }

    private static void SetUnixPermissions(string path)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            try
            {
                using var chmodProcess = Process.Start(new ProcessStartInfo
                {
                    FileName = "chmod",
                    Arguments = $"+rwx \"{path}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                });

                if (chmodProcess != null)
                {
                    chmodProcess.WaitForExit();
                    if (chmodProcess.ExitCode != 0)
                    {
                        Log($"chmod执行失败，退出码: {chmodProcess.ExitCode}");
                    }
                    else
                    {
                        Log($"已设置文件权限: {path}");
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"权限设置失败: {ex.Message}");
                Log($"建议手动执行: chmod +rwx \"{path}\"");
            }
        }
    }

    private static void StartCrossPlatformProcess(string appName)
    {
        try
        {
            string fullAppPath = Path.Combine(AppContext.BaseDirectory, appName);
            if (!File.Exists(fullAppPath))
            {
                Log($"程序文件不存在: {fullAppPath}");
                return;
            }

            var startInfo = new ProcessStartInfo
            {
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = RuntimeInformation.IsOSPlatform(OSPlatform.Windows),
                FileName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                    ? appName
                    : $"./{appName}"
            };

            using var process = Process.Start(startInfo);
            if (process != null)
            {
                Log($"程序已启动 [PID: {process.Id}]");
            }
            else
            {
                Log("程序启动失败（进程未创建）");
            }
        }
        catch (Exception ex)
        {
            Log($"程序启动失败: {ex.Message}");
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                Log($"建议手动启动: chmod +x {appName} && ./{appName}");
            }
        }
    }

    private static void HandlePlatformSpecificErrors(Exception ex)
    {
        Log($"错误详情: {ex}");

        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && ex is UnauthorizedAccessException)
        {
            Log("Linux/macOS 权限问题解决方案:");
            Log("1. 尝试使用sudo权限运行");
            Log("2. 检查文件所有权: ls -l [目标目录]");
            Log("3. 手动设置权限: chmod -R 755 [目标目录]");
        }
        else if (ex is IOException && ex.Message.Contains("被另一进程使用", StringComparison.OrdinalIgnoreCase))
        {
            Log("文件被占用，可能的原因:");
            Log("1. 主程序未完全退出");
            Log("2. 其他进程正在使用目标文件");
            Log("建议: 关闭相关进程后重试");
        }
    }
}
