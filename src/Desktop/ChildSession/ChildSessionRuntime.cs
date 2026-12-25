using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32;

namespace XXB.Desktop.ChildSession;

internal static class ChildSessionRuntime
{
    private const string RemoteDesktopPolicyPath =
        @"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services";
    private const string TerminalServerPath = @"SYSTEM\CurrentControlSet\Control\Terminal Server";
    private const string KeyboardClassPath =
        @"SYSTEM\CurrentControlSet\Control\Class\{4d36e96b-e325-11ce-bfc1-08002be10318}";

    public static void EnsureRemoteDesktopConnectionsEnabled()
    {
        if (IsRemoteDesktopDenied(RemoteDesktopPolicyPath) || IsRemoteDesktopDenied(TerminalServerPath))
            throw new InvalidOperationException(
                "Windows 当前禁止远程桌面连接，桌面分身无法建立本机 RDP 子会话。请先在 Windows“设置 > 系统 > 远程桌面”中启用远程桌面，再重试。");
    }

    public static void EnsureEnabled()
    {
        if (!WTSIsChildSessionsEnabled(out var enabled))
            throw LastError("无法检查 Windows 子会话状态");
        if (enabled)
            return;
        if (!WTSEnableChildSessions(true))
            throw LastError("无法启用 Windows 子会话");
        if (!WTSIsChildSessionsEnabled(out enabled) || !enabled)
            throw LastError("Windows 未能启用子会话");
    }

    public static uint? GetChildSessionId()
        => GetChildSessionId(out _);

    internal static uint? NormalizeChildSessionId(uint sessionId)
        => sessionId is 0 or uint.MaxValue ? null : sessionId;

    internal static bool IsSessionUnavailableError(int errorCode)
        => errorCode is ErrorFileNotFound or ErrorSessionNotFound or ErrorNotFound;

    public static uint? GetChildSessionId(out int? errorCode)
    {
        errorCode = null;
        try
        {
            if (!WTSGetChildSessionId(out var sessionId))
            {
                var lastError = Marshal.GetLastWin32Error();
                if (lastError != 0 && !IsSessionUnavailableError(lastError))
                    errorCode = lastError;
                return null;
            }

            if (NormalizeChildSessionId(sessionId) is not { } childSessionId)
                return null;

            if (WTSQuerySessionInformation(nint.Zero, childSessionId, WtsConnectState,
                    out var sessionInfo, out _))
            {
                if (sessionInfo != nint.Zero)
                    WTSFreeMemory(sessionInfo);
                return childSessionId;
            }

            var queryError = Marshal.GetLastWin32Error();
            if (IsSessionUnavailableError(queryError))
                return null;

            errorCode = queryError;
            return childSessionId;
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }
        catch (DllNotFoundException)
        {
            return null;
        }
    }

    public static void Logoff(uint sessionId)
        => Logoff(sessionId, wait: false);

    public static async Task LogoffAndWaitAsync(uint sessionId)
    {
        await Task.Run(() => Logoff(sessionId, wait: true))
            .WaitAsync(TimeSpan.FromSeconds(30));
    }

    public static uint? FindLoggedOnSessionId(string accountName)
    {
        if (string.IsNullOrWhiteSpace(accountName))
            return null;

        var targetUser = StripDomain(accountName);
        if (WTSEnumerateSessions(nint.Zero, 0, 1, out var sessionInfoPtr, out var sessionCount) == 0 ||
            sessionInfoPtr == nint.Zero)
            return null;

        try
        {
            var entrySize = Marshal.SizeOf<WtsSessionInfo>();
            for (var index = 0; index < sessionCount; index++)
            {
                var entryPtr = nint.Add(sessionInfoPtr, index * entrySize);
                var entry = Marshal.PtrToStructure<WtsSessionInfo>(entryPtr);
                if (entry.SessionId == 0)
                    continue;

                var sessionUser = ChildSessionProcessLauncher.SessionUser(entry.SessionId);
                if (string.IsNullOrWhiteSpace(sessionUser))
                    continue;

                if (string.Equals(sessionUser, accountName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(StripDomain(sessionUser), targetUser, StringComparison.OrdinalIgnoreCase))
                    return entry.SessionId;
            }
        }
        finally
        {
            WTSFreeMemory(sessionInfoPtr);
        }

        return null;
    }

    private static string StripDomain(string accountName)
    {
        var separator = accountName.IndexOf('\\');
        return separator >= 0 && separator < accountName.Length - 1
            ? accountName[(separator + 1)..]
            : accountName;
    }

    private static void Logoff(uint sessionId, bool wait)
    {
        if (!WTSLogoffSession(nint.Zero, sessionId, wait))
            throw LastError("无法注销桌面分身子会话");
    }

    public static IReadOnlyList<string> GetKeyboardClassFilters()
    {
        try
        {
            using var localMachine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var settings = localMachine.OpenSubKey(KeyboardClassPath);
            return settings?.GetValue("UpperFilters") as string[] ?? [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            return [];
        }
    }

    private static Win32Exception LastError(string message)
    {
        var errorCode = Marshal.GetLastWin32Error();
        var systemMessage = new Win32Exception(errorCode).Message;
        return new Win32Exception(errorCode,
            $"{message} (Win32={errorCode}, 0x{errorCode:X8}: {systemMessage})");
    }

    private static bool IsRemoteDesktopDenied(string registryPath)
    {
        try
        {
            using var localMachine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var settings = localMachine.OpenSubKey(registryPath);
            return settings?.GetValue("fDenyTSConnections") is int value && value != 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
    }

    private const int WtsConnectState = 8;
    private const int ErrorFileNotFound = 2;
    private const int ErrorSessionNotFound = 7022;
    private const int ErrorNotFound = 1168;

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSIsChildSessionsEnabled([MarshalAs(UnmanagedType.Bool)] out bool enabled);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSEnableChildSessions([MarshalAs(UnmanagedType.Bool)] bool enable);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSGetChildSessionId(out uint sessionId);

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformation(nint server, uint sessionId, int infoClass,
        out nint buffer, out uint bytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(nint memory);

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSLogoffSession(nint server, uint sessionId,
        [MarshalAs(UnmanagedType.Bool)] bool wait);

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int WTSEnumerateSessions(nint server, uint reserved, uint version,
        out nint sessionInfo, out uint count);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WtsSessionInfo
    {
        public uint SessionId;
        public string? WinStationName;
        public int State;
    }
}
