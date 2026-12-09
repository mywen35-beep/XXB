using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace XXB.Updater;

internal sealed class RestartManagerSession : IDisposable
{
    private const int ErrorMoreData = 234;
    private const int SessionKeyLength = 32;
    private const int MaximumFilesPerRegistration = 1_000;
    private uint sessionHandle;
    private bool shutdownRequested;
    private bool restartAttempted;

    private RestartManagerSession(uint sessionHandle)
    {
        this.sessionHandle = sessionHandle;
    }

    internal static RestartManagerSession? TryCreateForDirectory(
        string directory,
        out IReadOnlyList<AffectedProcess> affectedProcesses,
        out string? failure)
    {
        affectedProcesses = [];
        failure = null;
        RestartManagerSession? session = null;
        try
        {
            var files = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Select(Path.GetFullPath)
                .ToArray();
            if (files.Length == 0)
            {
                failure = "程序目录中没有可供 Restart Manager 检查的文件。";
                return null;
            }

            var sessionKey = new StringBuilder(SessionKeyLength + 1);
            var startResult = RmStartSession(out var sessionHandle, 0, sessionKey);
            if (startResult != 0)
                throw new Win32Exception(startResult, "无法启动 Windows Restart Manager 会话。");

            session = new RestartManagerSession(sessionHandle);
            foreach (var batch in files.Chunk(MaximumFilesPerRegistration))
            {
                var registerResult = RmRegisterResources(
                    sessionHandle,
                    checked((uint)batch.Length),
                    batch,
                    0,
                    IntPtr.Zero,
                    0,
                    IntPtr.Zero);
                if (registerResult != 0)
                    throw new Win32Exception(registerResult, "Restart Manager 无法登记程序文件。");
            }

            affectedProcesses = session.GetAffectedProcesses();
            return session;
        }
        catch (Exception error)
        {
            failure = error.Message;
            session?.Dispose();
            return null;
        }
    }

    internal int RequestShutdown()
    {
        shutdownRequested = true;
        return RmShutdown(sessionHandle, 0, IntPtr.Zero);
    }

    internal IReadOnlyList<AffectedProcess> RefreshAffectedProcesses() =>
        GetAffectedProcesses();

    internal string? TryRestartAffectedApplications()
    {
        if (!shutdownRequested || restartAttempted)
            return null;

        restartAttempted = true;
        var result = RmRestart(sessionHandle, 0, IntPtr.Zero);
        return result == 0
            ? null
            : new Win32Exception(result, "Windows 未能重新启动所有可恢复的程序。").Message;
    }

    public void Dispose()
    {
        if (sessionHandle == 0)
            return;

        RmEndSession(sessionHandle);
        sessionHandle = 0;
    }

    private IReadOnlyList<AffectedProcess> GetAffectedProcesses()
    {
        uint needed = 0;
        uint count = 0;
        var result = RmGetList(sessionHandle, out needed, ref count, null, out _);
        if (result == 0)
            return [];
        if (result != ErrorMoreData)
            throw new Win32Exception(result, "Restart Manager 无法查询受影响的程序。");

        for (var attempt = 0; attempt < 3; attempt++)
        {
            count = needed;
            var processInfo = new RestartManagerProcessInfo[checked((int)needed)];
            for (var index = 0; index < processInfo.Length; index++)
            {
                processInfo[index].AppName = "";
                processInfo[index].ServiceShortName = "";
            }

            result = RmGetList(sessionHandle, out needed, ref count, processInfo, out _);
            if (result == ErrorMoreData)
                continue;
            if (result != 0)
                throw new Win32Exception(result, "Restart Manager 无法查询受影响的程序。");

            return processInfo
                .Take(checked((int)count))
                .Select(info => new AffectedProcess(
                    info.Process.ProcessId,
                    string.IsNullOrWhiteSpace(info.AppName)
                        ? string.IsNullOrWhiteSpace(info.ServiceShortName)
                            ? $"进程 {info.Process.ProcessId}"
                            : info.ServiceShortName
                        : info.AppName))
                .DistinctBy(process => process.ProcessId)
                .ToArray();
        }

        throw new IOException("Restart Manager 查询进程时列表持续变化。");
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(
        out uint pSessionHandle,
        int dwSessionFlags,
        StringBuilder strSessionKey);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(
        uint dwSessionHandle,
        uint nFiles,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr, SizeParamIndex = 1)]
        string[] rgsFilenames,
        uint nApplications,
        IntPtr rgApplications,
        uint nServices,
        IntPtr rgsServiceNames);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmGetList(
        uint dwSessionHandle,
        out uint pnProcInfoNeeded,
        ref uint pnProcInfo,
        [In, Out] RestartManagerProcessInfo[]? rgAffectedApps,
        out uint lpdwRebootReasons);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmShutdown(uint dwSessionHandle, uint lActionFlags, IntPtr fnStatus);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmRestart(uint dwSessionHandle, uint dwRestartFlags, IntPtr fnStatus);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint dwSessionHandle);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RestartManagerProcessInfo
    {
        public RestartManagerUniqueProcess Process;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string AppName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string ServiceShortName;

        public int ApplicationType;
        public uint AppStatus;
        public uint TerminalServicesSessionId;

        [MarshalAs(UnmanagedType.Bool)]
        public bool Restartable;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RestartManagerUniqueProcess
    {
        public int ProcessId;
        public FILETIME ProcessStartTime;
    }

    internal sealed record AffectedProcess(int ProcessId, string Name);
}
