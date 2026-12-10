using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Forms;

namespace XXB.Updater;

internal static class Program
{
    private const long MaximumArchiveBytes = 4L * 1024 * 1024 * 1024;
    private const string PortableMarker = ".xxb-portable";
    private static readonly TimeSpan ApplicationExitTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan UpdatedStartupTimeout = TimeSpan.FromMinutes(2);
    private static readonly string[] RequiredRuntimeFiles =
    [
        "XXB.exe",
        "XXB.dll",
        "XXB.deps.json",
        "XXB.runtimeconfig.json",
        "coreclr.dll",
        "DirectML.dll",
        "msvcp140.dll",
        "msvcp140_1.dll",
        "vcruntime140.dll",
        "vcruntime140_1.dll",
        "assets/ocr/ch_PP-OCRv6_rec.onnx",
        "assets/ocr/ch_PP-OCRv6_det.onnx",
        "assets/ocr/ppocrv6_tiny_dict.txt",
        "assets/creature_catalog.xlsx"
    ];
    private static readonly string[] RequiredModelDirectories =
    [
        "assets/fish",
        "assets/baixian",
        "assets/haiyang"
    ];

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            Apply(ParseArguments(args));
            return 0;
        }
        catch (Exception error)
        {
            MessageBox.Show($"更新未完成。\n\n{error.Message}",
                "XXB 更新失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    private static void Apply(Arguments arguments)
    {
        var root = Path.GetFullPath(arguments.Root);
        var appDirectory = Path.Combine(root, "app");
        var updaterPath = Path.GetFullPath(Environment.ProcessPath
            ?? throw new InvalidOperationException("无法确定更新器路径。"));
        var expectedUpdaterPath = Path.Combine(root, "XXB.Updater.exe");
        var packagePath = Path.GetFullPath(arguments.Package);
        var workDirectory = Path.Combine(root, ".xxb-update");

        if (!updaterPath.Equals(expectedUpdaterPath, StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(appDirectory) ||
            !File.Exists(Path.Combine(appDirectory, PortableMarker)) ||
            !packagePath.StartsWith(Path.GetFullPath(workDirectory) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(Path.Combine(root, "XXB.exe")))
            throw new InvalidOperationException("更新器只支持完整解压的 XXB 便携版目录。");

        ValidateHashText(arguments.Sha256);
        ValidateVersion(arguments.CurrentVersion);
        ValidateVersion(arguments.TargetVersion);
        if (!Guid.TryParseExact(arguments.StartupToken, "N", out _))
            throw new ArgumentException("新版本启动确认标记无效。");

        WaitForApplication(arguments.WaitPid, appDirectory, ApplicationExitTimeout);
        VerifyArchiveHash(packagePath, arguments.Sha256);

        var currentVersion = ReadApplicationVersion(appDirectory);
        if (!currentVersion.Equals(arguments.CurrentVersion, StringComparison.Ordinal))
            throw new InvalidDataException($"当前程序版本为 {currentVersion}，与更新请求中的 {arguments.CurrentVersion} 不一致。");

        Directory.CreateDirectory(workDirectory);
        var stageDirectory = Path.Combine(workDirectory, $"stage-{Guid.NewGuid():N}");
        var backupDirectory = Path.Combine(workDirectory, $"backup-{Guid.NewGuid():N}");
        var failedDirectory = Path.Combine(workDirectory, $"failed-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stageDirectory);

        try
        {
            using (var archive = ZipFile.OpenRead(packagePath))
            {
                var archivePrefix = FindArchivePrefix(archive);
                var entries = IndexArchive(archive, archivePrefix);
                if (entries.TryGetValue("XXB-patch.json", out var patchEntry))
                    ApplyPatch(archive, entries, patchEntry, appDirectory, stageDirectory, arguments);
                else
                    ExtractFullPackage(archive, archivePrefix, stageDirectory);
            }

            PreserveNvidiaRuntime(appDirectory, stageDirectory);
            ValidateStagedApplication(stageDirectory, arguments.TargetVersion);
            SwapAndRestart(appDirectory, stageDirectory, backupDirectory, failedDirectory, packagePath,
                arguments.StartupToken, workDirectory, currentVersion, arguments.TargetVersion);
        }
        finally
        {
            TryDeleteDirectory(stageDirectory);
        }
    }

    private static Arguments ParseArguments(string[] args)
    {
        if (args.Length != 14)
            throw new ArgumentException("更新器启动参数无效。");

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 0; index < args.Length; index += 2)
        {
            if (!args[index].StartsWith("--", StringComparison.Ordinal) ||
                !values.TryAdd(args[index], args[index + 1]))
                throw new ArgumentException("更新器启动参数无效。");
        }

        return new Arguments(
            Required(values, "--root"),
            Required(values, "--package"),
            Required(values, "--sha256"),
            int.TryParse(Required(values, "--wait-pid"), out var pid) && pid > 0
                ? pid
                : throw new ArgumentException("应用进程号无效。"),
            Required(values, "--current-version"),
            Required(values, "--target-version"),
            Required(values, "--startup-token"));
    }

    private static string Required(IReadOnlyDictionary<string, string> values, string key) =>
        values.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new ArgumentException($"缺少更新参数 {key}。");

    private static void WaitForApplication(
        int processId,
        string appDirectory,
        TimeSpan timeout)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (process.HasExited)
                return;

            var executablePath = process.MainModule?.FileName;
            if (executablePath is null ||
                !Path.GetFullPath(executablePath).Equals(
                    Path.GetFullPath(Path.Combine(appDirectory, "XXB.exe")),
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("等待退出的进程不是当前 XXB 实例。");

            if (!process.WaitForExit(timeout))
                throw new TimeoutException("XXB 在限定时间内未能退出，更新未替换任何文件。");
        }
        catch (ArgumentException)
        {
            // The app may finish shutting down before the updater gets scheduled.
        }
    }

    private static void VerifyArchiveHash(string packagePath, string expectedHash)
    {
        using var stream = File.OpenRead(packagePath);
        var actualHash = Convert.ToHexString(SHA256.HashData(stream));
        if (!CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(actualHash), Convert.FromHexString(expectedHash)))
            throw new InvalidDataException("下载包 SHA-256 校验失败。");
    }

    private static string FindArchivePrefix(ZipArchive archive) =>
        archive.Entries.Any(entry =>
            entry.FullName.Equals("XXB/app/XXB.exe", StringComparison.OrdinalIgnoreCase) ||
            entry.FullName.Equals("XXB/XXB-patch.json", StringComparison.OrdinalIgnoreCase))
            ? "XXB/"
            : "";

    private static Dictionary<string, ZipArchiveEntry> IndexArchive(ZipArchive archive, string archivePrefix)
    {
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        long expandedBytes = 0;
        foreach (var entry in archive.Entries)
        {
            ValidateArchivePath(entry.FullName);
            var key = NormalizeArchivePath(entry.FullName, archivePrefix);
            if (key.Length == 0 && entry.Name.Length == 0)
                continue;
            if (key.Length == 0 || !entries.TryAdd(key, entry))
                throw new InvalidDataException($"更新包包含重复或空路径：{entry.FullName}");

            if (entry.Name.Length > 0)
            {
                expandedBytes = checked(expandedBytes + entry.Length);
                if (expandedBytes > MaximumArchiveBytes)
                    throw new InvalidDataException("更新包解压后超过允许大小。");
            }
        }

        return entries;
    }

    private static void ExtractFullPackage(
        ZipArchive archive,
        string archivePrefix,
        string stageDirectory)
    {
        var foundExecutable = false;
        foreach (var entry in archive.Entries)
        {
            var name = NormalizeArchivePath(entry.FullName, archivePrefix);
            if (name.Length == 0 || entry.Name.Length == 0 ||
                !name.StartsWith("app/", StringComparison.OrdinalIgnoreCase))
                continue;

            var relativePath = name["app/".Length..];
            if (relativePath.Length == 0 || IsNvidiaPath(relativePath))
                continue;

            var destination = ResolveSafePath(stageDirectory, relativePath);
            if (entry.Name.Length == 0)
            {
                Directory.CreateDirectory(destination);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var input = entry.Open();
            using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            input.CopyTo(output);
            if (relativePath.Equals("XXB.exe", StringComparison.OrdinalIgnoreCase))
                foundExecutable = true;
        }

        if (!foundExecutable)
            throw new InvalidDataException("全量包中缺少 app/XXB.exe。");
    }

    private static void ApplyPatch(
        ZipArchive archive,
        IReadOnlyDictionary<string, ZipArchiveEntry> entries,
        ZipArchiveEntry patchEntry,
        string appDirectory,
        string stageDirectory,
        Arguments arguments)
    {
        if (patchEntry.Length > 4 * 1024 * 1024)
            throw new InvalidDataException("增量包清单超过允许大小。");

        PatchManifest manifest;
        using (var stream = patchEntry.Open())
        {
            manifest = JsonSerializer.Deserialize<PatchManifest>(stream)
                ?? throw new InvalidDataException("增量包清单为空。");
        }

        if (manifest.SchemaVersion != 1 ||
            !manifest.FromVersion.Equals(arguments.CurrentVersion, StringComparison.Ordinal) ||
            !manifest.Version.Equals(arguments.TargetVersion, StringComparison.Ordinal))
            throw new InvalidDataException("增量包不适用于当前程序版本。");

        ValidatePatchBase(appDirectory);
        CopyDirectory(appDirectory, stageDirectory, excludeNvidia: true);
        var fileEntries = new Dictionary<string, PatchFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in manifest.Files)
        {
            ValidateRelativePath(file.Path);
            ValidateHashText(file.Sha256);
            if (IsNvidiaPath(file.Path) || !fileEntries.TryAdd(file.Path, file))
                throw new InvalidDataException($"增量包包含无效或重复文件：{file.Path}");
        }

        var deletions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in manifest.Deleted)
        {
            ValidateRelativePath(path);
            if (IsNvidiaPath(path) ||
                path.Equals(PortableMarker, StringComparison.OrdinalIgnoreCase) ||
                !deletions.Add(path))
                throw new InvalidDataException($"增量包包含无效或重复删除路径：{path}");
        }

        if (fileEntries.Keys.Any(deletions.Contains))
            throw new InvalidDataException("增量包同时修改并删除了同一文件。");

        var deletedEntry = entries.TryGetValue("DELETED.txt", out var listedDeletes)
            ? listedDeletes
            : throw new InvalidDataException("增量包缺少 DELETED.txt。");
        using (var reader = new StreamReader(deletedEntry.Open(), Encoding.UTF8))
        {
            var listed = reader.ReadToEnd()
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.StartsWith("app/", StringComparison.OrdinalIgnoreCase)
                    ? line["app/".Length..]
                    : throw new InvalidDataException("DELETED.txt 中存在无效路径。"))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!listed.SetEquals(deletions))
                throw new InvalidDataException("DELETED.txt 与增量清单不一致。");
        }

        var expectedEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "XXB-patch.json",
            "DELETED.txt"
        };
        foreach (var pair in fileEntries)
        {
            var archiveName = $"app/{pair.Key}";
            expectedEntries.Add(archiveName);
            if (!entries.TryGetValue(archiveName, out var entry))
                throw new InvalidDataException($"增量包缺少文件：{pair.Key}");

            var destination = ResolveSafePath(stageDirectory, pair.Key);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using (var input = entry.Open())
            using (var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None))
                input.CopyTo(output);

            if (!HashFile(destination).Equals(pair.Value.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"增量文件 SHA-256 校验失败：{pair.Key}");
        }

        foreach (var path in deletions)
            File.Delete(ResolveSafePath(stageDirectory, path));

        var actualFiles = entries
            .Where(pair => pair.Value.Name.Length > 0)
            .Select(pair => pair.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!actualFiles.SetEquals(expectedEntries))
            throw new InvalidDataException("增量包包含未列出的文件。");
    }

    private static void PreserveNvidiaRuntime(string appDirectory, string stageDirectory)
    {
        var source = Path.Combine(appDirectory, "nvidia");
        if (Directory.Exists(source))
            CopyDirectory(source, Path.Combine(stageDirectory, "nvidia"), excludeNvidia: false);
    }

    private static void ValidateStagedApplication(string stageDirectory, string targetVersion)
    {
        if (!File.Exists(Path.Combine(stageDirectory, "XXB.exe")) ||
            !File.Exists(Path.Combine(stageDirectory, PortableMarker)))
            throw new InvalidDataException("更新后的程序缺少可执行文件或便携版标记。");

        ValidateApplicationFiles(stageDirectory);
        var stagedVersion = ReadApplicationVersion(stageDirectory);
        if (!stagedVersion.Equals(targetVersion, StringComparison.Ordinal))
            throw new InvalidDataException($"更新包中的程序版本为 {stagedVersion}，预期为 {targetVersion}。");
    }

    private static void ValidateApplicationFiles(string appDirectory)
    {
        foreach (var relativePath in RequiredRuntimeFiles)
        {
            if (!File.Exists(Path.Combine(appDirectory,
                    relativePath.Replace('/', Path.DirectorySeparatorChar))))
                throw new InvalidDataException($"更新后的程序缺少运行文件：{relativePath}");
        }

        foreach (var relativeDirectory in RequiredModelDirectories)
        {
            var modelDirectory = Path.Combine(appDirectory,
                relativeDirectory.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(modelDirectory) ||
                !Directory.EnumerateFiles(modelDirectory, "*.onnx", SearchOption.TopDirectoryOnly).Any())
                throw new InvalidDataException($"更新后的程序缺少模型目录或 ONNX 模型：{relativeDirectory}");
        }
    }

    private static void ValidatePatchBase(string appDirectory)
    {
        string[] requiredFiles =
        [
            ".xxb-portable",
            "XXB.exe",
            "XXB.dll",
            "XXB.deps.json",
            "XXB.runtimeconfig.json",
            "coreclr.dll",
            "DirectML.dll",
            "msvcp140.dll",
            "msvcp140_1.dll",
            "vcruntime140.dll",
            "vcruntime140_1.dll"
        ];
        foreach (var relativePath in requiredFiles)
        {
            if (!File.Exists(Path.Combine(appDirectory, relativePath)))
                throw new InvalidDataException($"当前安装缺少增量更新所需文件：{relativePath}，请重新下载完整包后更新。");
        }
    }

    private static string ReadApplicationVersion(string appDirectory)
    {
        var assemblyPath = Path.Combine(appDirectory, "XXB.dll");
        if (!File.Exists(assemblyPath))
            throw new InvalidDataException("应用目录缺少 XXB.dll。");

        var version = AssemblyName.GetAssemblyName(assemblyPath).Version
            ?? throw new InvalidDataException("无法读取应用版本。");
        return $"{version.Major}.{version.Minor}.{Math.Max(version.Build, 0)}";
    }

    private static void SwapAndRestart(
        string appDirectory,
        string stageDirectory,
        string backupDirectory,
        string failedDirectory,
        string packagePath,
        string startupToken,
        string workDirectory,
        string previousVersion,
        string targetVersion)
    {
        var originalMoved = false;
        RestartManagerSession? restartManager = null;
        StartupWaitDialog? startupWaitDialog = null;
        var signalPath = Path.Combine(workDirectory, $"started-{startupToken}.ack");
        var failurePath = Path.Combine(workDirectory, $"started-{startupToken}.failed");
        File.Delete(signalPath);
        File.Delete(failurePath);
        try
        {
            try
            {
                MoveDirectoryWithRetry(appDirectory, backupDirectory);
            }
            catch (IOException firstMoveFailure)
            {
                restartManager = RestartManagerSession.TryCreateForDirectory(
                    appDirectory, out var affectedProcesses, out var restartManagerFailure);
                var moveFailure = firstMoveFailure;
                while (true)
                {
                    var choice = ShowLockedDirectoryDialog(
                        appDirectory, moveFailure, affectedProcesses, restartManagerFailure);
                    if (choice == DialogResult.Cancel)
                    {
                        StartApplication(appDirectory);
                        return;
                    }

                    if (choice == DialogResult.Yes && restartManager is not null)
                    {
                        var shutdownResult = restartManager.RequestShutdown();
                        restartManagerFailure = shutdownResult == 0
                            ? null
                            : $"Restart Manager 请求关闭程序失败（错误 {shutdownResult}）。";
                    }

                    try
                    {
                        MoveDirectoryWithRetry(appDirectory, backupDirectory);
                        break;
                    }
                    catch (IOException retryFailure)
                    {
                        moveFailure = retryFailure;
                        try
                        {
                            affectedProcesses = restartManager?.RefreshAffectedProcesses() ?? [];
                        }
                        catch (Exception error)
                        {
                            affectedProcesses = [];
                            restartManagerFailure = error.Message;
                        }
                    }
                }
            }

            originalMoved = true;
            MoveDirectoryWithRetry(stageDirectory, appDirectory);
            startupWaitDialog = TryCreateStartupWaitDialog(
                targetVersion, previousVersion, UpdatedStartupTimeout);
            StartApplication(appDirectory, startupToken);
            WaitForUpdatedStartup(signalPath, failurePath, startupWaitDialog);
            startupWaitDialog?.ShowCompleted(targetVersion);
            startupWaitDialog?.HoldVisible(TimeSpan.FromMilliseconds(700));
        }
        catch (Exception updateFailure)
        {
            if (!originalMoved)
                throw new IOException($"未能备份当前程序，旧版本保持原样。{updateFailure.Message}", updateFailure);

            startupWaitDialog?.ShowRollback(previousVersion);
            startupWaitDialog?.PumpMessages();
            var stopFailure = StopUpdatedApplication(appDirectory, startupWaitDialog);
            if (stopFailure is not null)
            {
                startupWaitDialog?.ShowRollbackFailure();
                throw new IOException(
                    $"新版本未能确认启动，无法安全关闭它以执行回滚。旧版本备份保留在：{backupDirectory}\n{stopFailure}\n原始错误：{updateFailure.Message}",
                    updateFailure);
            }

            var rollbackFailure = stopFailure;
            var restored = false;
            if (Directory.Exists(appDirectory))
            {
                try
                {
                    MoveDirectoryWithRetry(appDirectory, failedDirectory);
                }
                catch (Exception error)
                {
                    rollbackFailure = CombineFailures(rollbackFailure, error.Message);
                }
            }

            if (!Directory.Exists(appDirectory) && Directory.Exists(backupDirectory))
            {
                try
                {
                    if (ReadApplicationVersion(backupDirectory) != previousVersion)
                        throw new InvalidDataException($"本次备份的版本与预期的 v{previousVersion} 不符。");
                    MoveDirectoryWithRetry(backupDirectory, appDirectory);
                    restored = ReadApplicationVersion(appDirectory) == previousVersion;
                }
                catch (Exception error)
                {
                    rollbackFailure = CombineFailures(rollbackFailure, error.Message);
                }
            }
            if (!restored)
            {
                var backupMessage = Directory.Exists(backupDirectory)
                    ? $"旧版本备份保留在：{backupDirectory}"
                    : "旧版本目录状态无法确认，请勿删除更新目录。";
                startupWaitDialog?.ShowRollbackFailure();
                throw new IOException(
                    $"新版本启动失败，自动回滚也未完成。{backupMessage}\n{rollbackFailure}\n原始错误：{updateFailure.Message}",
                    updateFailure);
            }

            var restoredMessage = $"已恢复 v{previousVersion}，程序目录：{appDirectory}";
            TraceUpdateResult(appDirectory, $"v{targetVersion} 启动失败：{updateFailure.Message}\n{restoredMessage}");
            TryDeleteDirectory(failedDirectory);
            startupWaitDialog?.ShowRestored(previousVersion);
            startupWaitDialog?.HoldVisible(TimeSpan.FromMilliseconds(1_200));
            try
            {
                StartApplication(appDirectory);
            }
            catch (Exception error)
            {
                throw new IOException(
                    $"新版本启动失败。{restoredMessage}。自动启动旧版本失败：{error.Message}",
                    updateFailure);
            }

            throw new InvalidOperationException(
                $"新版本启动失败。{restoredMessage}，并已重新启动。\n{updateFailure.Message}",
                updateFailure);
        }
        finally
        {
            startupWaitDialog?.CloseFromUpdater();
            var restartFailure = restartManager?.TryRestartAffectedApplications();
            restartManager?.Dispose();
            if (restartFailure is not null)
            {
                MessageBox.Show(
                    $"更新流程已结束，但 Windows 未能重新启动所有可恢复的占用程序。\n\n{restartFailure}",
                    "XXB 更新提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        TryDeleteDirectory(backupDirectory);
        try
        {
            File.Delete(signalPath);
            File.Delete(packagePath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine(error);
        }
    }

    private static void TraceUpdateResult(string appDirectory, string message)
    {
        var logDirectory = Path.Combine(Path.GetDirectoryName(appDirectory)!, "data", "logs");
        try
        {
            Directory.CreateDirectory(logDirectory);
            File.AppendAllText(Path.Combine(logDirectory, "update.log"),
                $"[{DateTimeOffset.Now:O}] {message}{Environment.NewLine}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine(error);
        }
    }

    private static DialogResult ShowLockedDirectoryDialog(
        string appDirectory,
        Exception moveFailure,
        IReadOnlyList<RestartManagerSession.AffectedProcess> affectedProcesses,
        string? restartManagerFailure)
    {
        var message = new StringBuilder()
            .AppendLine("Windows 仍不允许替换程序目录。")
            .AppendLine()
            .AppendLine(moveFailure.GetBaseException().Message)
            .AppendLine();

        if (affectedProcesses.Count > 0)
        {
            message.AppendLine("Restart Manager 检测到正在使用程序文件的进程：");
            foreach (var process in affectedProcesses.Take(12))
                message.AppendLine($"- {process.Name} (PID {process.ProcessId})");
            if (affectedProcesses.Count > 12)
                message.AppendLine($"另有 {affectedProcesses.Count - 12} 个进程。");
            message.AppendLine();
            message.AppendLine("是：请求 Windows 关闭这些程序并重试");
            message.AppendLine("请先保存未保存的工作；未注册自动重启的程序之后需要手动打开。");
            message.AppendLine("否：我已手动关闭占用程序，立即重试");
            message.AppendLine("取消：重新启动旧版并取消更新");
            if (restartManagerFailure is not null)
                message.AppendLine($"\nRestart Manager 诊断：{restartManagerFailure}");

            return MessageBox.Show(
                message.ToString(), "XXB 更新遇到文件占用",
                MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning);
        }

        message.AppendLine("Restart Manager 未能识别具体占用进程，可能是系统服务或安全软件。");
        message.AppendLine($"占用目录：{appDirectory}");
        message.AppendLine();
        message.AppendLine("重试：关闭可能正在使用程序目录的软件后重试");
        message.AppendLine("取消：重新启动旧版并取消更新");
        if (restartManagerFailure is not null)
            message.AppendLine($"\nRestart Manager 诊断：{restartManagerFailure}");

        return MessageBox.Show(
            message.ToString(), "XXB 更新遇到文件占用",
            MessageBoxButtons.RetryCancel, MessageBoxIcon.Warning);
    }

    private static void StartApplication(string appDirectory, string? startupToken = null)
    {
        var packageRoot = Path.GetDirectoryName(appDirectory)!;
        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(packageRoot, "XXB.exe"),
            WorkingDirectory = packageRoot,
            UseShellExecute = false
        };
        if (startupToken is not null)
        {
            startInfo.ArgumentList.Add("--update-startup-token");
            startInfo.ArgumentList.Add(startupToken);
        }

        using var process = Process.Start(startInfo);
        if (process is null)
            throw new InvalidOperationException("Windows 未能重新启动 XXB。");
    }

    private static StartupWaitDialog? TryCreateStartupWaitDialog(
        string targetVersion,
        string previousVersion,
        TimeSpan timeout)
    {
        StartupWaitDialog? dialog = null;
        try
        {
            dialog = new StartupWaitDialog(targetVersion, previousVersion, timeout);
            dialog.Show();
            dialog.PumpMessages();
            return dialog;
        }
        catch (Exception error)
        {
            dialog?.Dispose();
            Debug.WriteLine($"无法显示更新状态窗口：{error}");
            return null;
        }
    }

    private static void WaitForUpdatedStartup(
        string signalPath,
        string failurePath,
        StartupWaitDialog? dialog)
    {
        var stopwatch = Stopwatch.StartNew();
        var lastRemainingSeconds = -1;
        while (stopwatch.Elapsed < UpdatedStartupTimeout)
        {
            if (File.Exists(signalPath))
                return;
            if (File.Exists(failurePath))
                throw new InvalidOperationException("新版本启动流程被取消，未完成启动确认。");

            var remainingSeconds = Math.Max(0,
                (int)Math.Ceiling((UpdatedStartupTimeout - stopwatch.Elapsed).TotalSeconds));
            if (remainingSeconds != lastRemainingSeconds)
            {
                dialog?.SetRemaining(TimeSpan.FromSeconds(remainingSeconds));
                lastRemainingSeconds = remainingSeconds;
            }
            dialog?.PumpMessages();
            Thread.Sleep(250);
        }

        throw new TimeoutException(
            $"新版在 {UpdatedStartupTimeout.TotalSeconds:0} 秒内未完成启动确认。");
    }

    private static string? StopUpdatedApplication(
        string appDirectory,
        StartupWaitDialog? dialog)
    {
        var expectedPath = Path.GetFullPath(Path.Combine(appDirectory, "XXB.exe"));
        var failures = new List<string>();
        foreach (var process in Process.GetProcessesByName("XXB"))
        {
            using (process)
            {
                try
                {
                    if (!Path.GetFullPath(process.MainModule?.FileName ?? "")
                        .Equals(expectedPath, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (process.HasExited)
                        continue;
                    if (WaitForExitWithMessagePump(process, TimeSpan.FromSeconds(2), dialog))
                        continue;

                    if (process.CloseMainWindow() &&
                        WaitForExitWithMessagePump(process, TimeSpan.FromSeconds(3), dialog))
                        continue;
                    if (process.HasExited)
                        continue;
                    process.Kill(entireProcessTree: true);
                    if (!WaitForExitWithMessagePump(process, TimeSpan.FromSeconds(5), dialog))
                        failures.Add($"无法关闭新版进程 {process.Id}");
                }
                catch (Exception error)
                {
                    try
                    {
                        if (process.HasExited)
                            continue;
                    }
                    catch
                    {
                        // Retain the original process error if its exit state is unavailable.
                    }
                    failures.Add($"无法关闭新版进程 {process.Id}：{error.Message}");
                }
            }
        }

        return failures.Count == 0 ? null : string.Join("；", failures);
    }

    private static bool WaitForExitWithMessagePump(
        Process process,
        TimeSpan timeout,
        StartupWaitDialog? dialog)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            if (process.WaitForExit(100))
                return true;
            dialog?.PumpMessages();
        }

        return process.HasExited;
    }

    private static void MoveDirectoryWithRetry(string source, string destination)
    {
        Exception? lastError = null;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                Directory.Move(source, destination);
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                lastError = error;
                if (attempt < 7)
                    Thread.Sleep(250);
            }
        }

        throw new IOException($"目录替换重试后仍失败：{source} -> {destination}：{lastError?.Message}",
            lastError);
    }

    private static string? CombineFailures(string? first, string second) =>
        string.IsNullOrWhiteSpace(first) ? second : $"{first}；{second}";

    private static void CopyDirectory(string source, string destination, bool excludeNvidia)
    {
        Directory.CreateDirectory(destination);
        foreach (var entry in Directory.EnumerateFileSystemEntries(source))
        {
            var name = Path.GetFileName(entry);
            if (excludeNvidia && name.Equals("nvidia", StringComparison.OrdinalIgnoreCase))
                continue;

            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"不支持更新目录中的符号链接：{entry}");

            var target = Path.Combine(destination, name);
            if ((attributes & FileAttributes.Directory) != 0)
                CopyDirectory(entry, target, excludeNvidia: false);
            else
                File.Copy(entry, target, overwrite: false);
        }
    }

    private static string ResolveSafePath(string root, string relativePath)
    {
        ValidateRelativePath(relativePath);
        var destination = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        var rootPrefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!destination.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("更新包路径越过应用目录。");
        return destination;
    }

    private static string NormalizeArchivePath(string path, string archivePrefix)
    {
        if (archivePrefix.Length > 0)
        {
            if (!path.StartsWith(archivePrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"更新包路径不在预期目录中：{path}");
            path = path[archivePrefix.Length..];
        }

        return path.TrimEnd('/');
    }

    private static void ValidateArchivePath(string path)
    {
        if (path.Contains('\\') || path.Contains(':'))
            throw new InvalidDataException($"更新包包含无效路径：{path}");

        var trimmed = path.TrimEnd('/');
        if (trimmed.Length == 0)
            throw new InvalidDataException("更新包包含空路径。");
        ValidateRelativePath(trimmed);
    }

    private static void ValidateRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) ||
            path.StartsWith("/", StringComparison.Ordinal) ||
            path.Contains('\\') ||
            path.Contains(':') ||
            path.Split('/').Any(segment => segment.Length == 0 || segment is "." or ".."))
            throw new InvalidDataException($"更新包包含无效路径：{path}");
    }

    private static bool IsNvidiaPath(string path) =>
        path.Equals("nvidia", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("nvidia/", StringComparison.OrdinalIgnoreCase);

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void ValidateHashText(string value)
    {
        if (value.Length != 64 || value.Any(character => !Uri.IsHexDigit(character)))
            throw new InvalidDataException("更新包 SHA-256 格式无效。");
    }

    private static void ValidateVersion(string value)
    {
        if (!Version.TryParse(value, out var version) || version.Build < 0 ||
            value != $"{version.Major}.{version.Minor}.{version.Build}")
            throw new InvalidDataException("更新版本号无效。");
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // A leftover staging or backup directory is recoverable and must not hide the update result.
        }
    }

    private sealed record Arguments(
        string Root,
        string Package,
        string Sha256,
        int WaitPid,
        string CurrentVersion,
        string TargetVersion,
        string StartupToken);

    private sealed class PatchManifest
    {
        [JsonPropertyName("schemaVersion")]
        public int SchemaVersion { get; init; }

        [JsonPropertyName("fromVersion")]
        public string FromVersion { get; init; } = "";

        [JsonPropertyName("version")]
        public string Version { get; init; } = "";

        [JsonPropertyName("files")]
        public List<PatchFile> Files { get; init; } = [];

        [JsonPropertyName("deleted")]
        public List<string> Deleted { get; init; } = [];
    }

    private sealed class PatchFile
    {
        [JsonPropertyName("path")]
        public string Path { get; init; } = "";

        [JsonPropertyName("sha256")]
        public string Sha256 { get; init; } = "";
    }
}
