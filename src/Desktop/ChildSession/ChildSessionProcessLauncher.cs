using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace XXB.Desktop.ChildSession;

internal static class ChildSessionProcessLauncher
{
    private const uint WtsUserName = 5;
    private const uint WtsDomainName = 7;

    private const int TaskCreateOrUpdate = 6;
    private const int TaskLogonInteractiveToken = 3;
    private const int TaskActionExec = 0;
    private const int TaskRunUseSessionId = 4;
    private const int TaskRunLevelHighest = 1;

    public static void Launch(string executablePath, uint sessionId, params string[] arguments)
    {
        if (!File.Exists(executablePath))
            throw new FileNotFoundException("所选程序不存在。", executablePath);

        object? scheduler = null;
        object? folder = null;
        object? definition = null;
        object? principalObject = null;
        object? settingsObject = null;
        object? actionsObject = null;
        object? actionObject = null;
        object? registeredTask = null;
        object? runningTask = null;
        string taskName = $"XXB-ChildSession-{Guid.NewGuid():N}";
        Exception? launchError = null;
        Exception? cleanupError = null;
        dynamic? dynamicFolder = null;
        var launchStage = "初始化任务计划程序";
        // 分身会话实际登录的账号（凭据窗口里可以填别的账号）；查不到时退回当前进程的用户。
        var taskUser = SessionUser(sessionId) ?? WindowsIdentity.GetCurrent().Name;

        try
        {
            var schedulerType = Type.GetTypeFromProgID("Schedule.Service")
                ?? throw new InvalidOperationException("Windows 任务计划程序服务不可用。");
            scheduler = Activator.CreateInstance(schedulerType)
                ?? throw new InvalidOperationException("无法连接 Windows 任务计划程序。");
            dynamic service = scheduler;
            launchStage = "连接任务计划程序服务";
            service.Connect(null, null, null, null);
            launchStage = "打开根任务文件夹";
            folder = service.GetFolder("\\");
            dynamicFolder = folder;
            launchStage = "创建任务定义";
            definition = service.NewTask(0);
            dynamic task = definition;
            launchStage = "读取任务运行身份";
            principalObject = task.Principal;
            dynamic principal = principalObject;
            launchStage = "设置任务运行用户";
            principal.UserId = taskUser;
            launchStage = "设置任务登录类型";
            principal.LogonType = TaskLogonInteractiveToken;
            launchStage = "设置任务权限级别";
            principal.RunLevel = TaskRunLevelHighest;

            launchStage = "读取任务运行选项";
            settingsObject = task.Settings;
            dynamic settings = settingsObject;
            launchStage = "启用任务";
            settings.Enabled = true;
            launchStage = "设置电池启动选项";
            settings.DisallowStartIfOnBatteries = false;
            launchStage = "设置电池运行选项";
            settings.StopIfGoingOnBatteries = false;
            launchStage = "设置任务运行时限";
            settings.ExecutionTimeLimit = "PT0S";

            launchStage = "读取任务操作列表";
            actionsObject = task.Actions;
            dynamic actions = actionsObject;
            launchStage = "创建程序启动操作";
            actionObject = actions.Create(TaskActionExec);
            dynamic action = actionObject;
            launchStage = "设置程序路径";
            action.Path = Path.GetFullPath(executablePath);
            launchStage = "设置程序工作目录";
            action.WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(executablePath)) ?? "";
            launchStage = "设置程序参数";
            action.Arguments = string.Join(" ", arguments.Select(QuoteArgument));

            launchStage = "注册临时计划任务";
            registeredTask = dynamicFolder.RegisterTaskDefinition(taskName, definition,
                TaskCreateOrUpdate, taskUser, null, TaskLogonInteractiveToken, null);
            dynamic registered = registeredTask;
            launchStage = "运行临时计划任务";
            runningTask = registered.RunEx(null, TaskRunUseSessionId, sessionId, null);
        }
        catch (Exception error)
        {
            var cause = error.GetBaseException();
            var hresult = $"HRESULT=0x{unchecked((uint)cause.HResult):X8}";
            launchError = new InvalidOperationException(
                $"任务计划程序在“{launchStage}”阶段失败（UserId={taskUser}）：{cause.GetType().Name}: {cause.Message} ({hresult})",
                error);
        }
        finally
        {
            if (dynamicFolder is not null)
            {
                try
                {
                    launchStage = "删除临时计划任务";
                    dynamicFolder.DeleteTask(taskName, 0);
                }
                catch (Exception error)
                {
                    cleanupError = error;
                }
            }

            Release(runningTask);
            Release(registeredTask);
            Release(actionObject);
            Release(actionsObject);
            Release(settingsObject);
            Release(principalObject);
            Release(definition);
            Release(folder);
            Release(scheduler);
        }

        if (launchError is not null)
            throw new InvalidOperationException($"无法在桌面分身中启动程序：{launchError.Message}", launchError);
        if (cleanupError is not null)
            throw new InvalidOperationException("程序启动请求已发送，但临时计划任务未能删除。", cleanupError);
    }

    private static string QuoteArgument(string argument)
    {
        var builder = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var character in argument)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }

            if (character == '"')
                builder.Append('\\', backslashes * 2 + 1);
            else
                builder.Append('\\', backslashes);
            builder.Append(character);
            backslashes = 0;
        }

        builder.Append('\\', backslashes * 2);
        builder.Append('"');
        return builder.ToString();
    }

    private static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
            Marshal.FinalReleaseComObject(value);
    }

    /// <summary>返回 "DOMAIN\user" 形式的会话登录账号；会话不存在或查询失败时返回 null。</summary>
    internal static string? SessionUser(uint sessionId)
    {
        var user = QuerySessionString(sessionId, WtsUserName);
        if (string.IsNullOrWhiteSpace(user))
            return null;
        var domain = QuerySessionString(sessionId, WtsDomainName);
        return string.IsNullOrWhiteSpace(domain) ||
               domain.Equals("NT AUTHORITY", StringComparison.OrdinalIgnoreCase) ||
               domain.Equals("WINDOW MANAGER", StringComparison.OrdinalIgnoreCase)
            ? user
            : $@"{domain}\{user}";
    }

    private static string? QuerySessionString(uint sessionId, uint infoClass)
    {
        if (!WTSQuerySessionInformation(nint.Zero, sessionId, infoClass, out var buffer, out var bytesReturned))
            return null;
        try
        {
            return buffer == 0 || bytesReturned <= 0
                ? null
                : Marshal.PtrToStringUni(buffer);
        }
        finally
        {
            if (buffer != 0)
                WTSFreeMemory(buffer);
        }
    }

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformation(nint server, uint sessionId, uint infoClass,
        out nint buffer, out uint bytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(nint memory);
}
