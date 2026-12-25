using System.Runtime.InteropServices;
using System.Security.Principal;

namespace XXB.Desktop.ChildSession;

internal sealed record ChildSessionAccountOption(string AccountName, string DisplayName, bool IsCurrent, bool IsAdministrator, bool IsCustom = false);

internal static class WindowsAccountEnumerator
{
    private const uint FilterNormalAccount = 0x0002;
    private const uint UfAccountDisable = 0x0002;
    private const uint MaxPreferredLength = 0xFFFFFFFF;
    private const int ErrorSuccess = 0;
    private const int ErrorMoreData = 234;

    public static IReadOnlyList<ChildSessionAccountOption> GetLocalAccountOptions(string currentUserName)
    {
        var adminAccounts = GetAdministratorMemberNames();
        var machine = Environment.MachineName;
        var accounts = new List<ChildSessionAccountOption>
        {
            new(currentUserName, $"{currentUserName}（当前）", IsCurrent: true, IsAdministrator: true)
        };

        var localNames = GetEnabledLocalAccountNames();
        foreach (var rawName in localNames)
        {
            var fullName = string.IsNullOrWhiteSpace(machine) ? rawName : $@"{machine}\{rawName}";
            if (string.Equals(fullName, currentUserName, StringComparison.OrdinalIgnoreCase))
                continue;

            var isAdmin = adminAccounts.Contains(fullName) || adminAccounts.Contains(rawName);
            var displayName = isAdmin ? fullName : $"{fullName}（非管理员）";
            accounts.Add(new ChildSessionAccountOption(fullName, displayName, IsCurrent: false, IsAdministrator: isAdmin));
        }

        accounts.Add(new ChildSessionAccountOption("", "其他账号（手动输入）", IsCurrent: false, IsAdministrator: true, IsCustom: true));
        return accounts;
    }

    public static IReadOnlyList<string> GetEnabledLocalAccountNames()
    {
        var accounts = new List<string>();
        var resumeHandle = 0u;
        int status;

        try
        {
            do
            {
                status = NetUserEnum(
                    null,
                    1,
                    FilterNormalAccount,
                    out var buffer,
                    MaxPreferredLength,
                    out var entriesRead,
                    out _,
                    ref resumeHandle);

                if (status is not (ErrorSuccess or ErrorMoreData) || buffer == nint.Zero)
                    break;

                try
                {
                    var itemSize = Marshal.SizeOf<UserInfo1>();
                    for (var index = 0; index < entriesRead; index++)
                    {
                        var itemPtr = nint.Add(buffer, index * itemSize);
                        var info = Marshal.PtrToStructure<UserInfo1>(itemPtr);
                        if ((info.Flags & UfAccountDisable) != 0 || string.IsNullOrWhiteSpace(info.Name))
                            continue;

                        accounts.Add(info.Name);
                    }
                }
                finally
                {
                    _ = NetApiBufferFree(buffer);
                }
            }
            while (status == ErrorMoreData);
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            return [];
        }

        return accounts
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static HashSet<string> GetAdministratorMemberNames()
    {
        var groupName = ResolveGroupName("S-1-5-32-544", "Administrators");
        return GetLocalGroupMemberNames(groupName);
    }

    public static bool IsAdministrator(string accountName)
    {
        if (string.IsNullOrWhiteSpace(accountName))
            return false;

        var rawName = StripDomain(accountName);
        var admins = GetAdministratorMemberNames();
        return admins.Contains(accountName) || admins.Contains(rawName);
    }

    public static bool TryAddToAdministrators(string accountName, out string? error)
    {
        return TryAddToLocalGroup(accountName, "S-1-5-32-544", "Administrators", out error);
    }

    public static bool CanLogonThroughRemoteDesktop(string accountName)
    {
        if (string.IsNullOrWhiteSpace(accountName))
            return false;

        if (IsAdministrator(accountName))
            return true;

        var rawName = StripDomain(accountName);
        var rdpGroup = ResolveGroupName("S-1-5-32-555", "Remote Desktop Users");
        var rdpMembers = GetLocalGroupMemberNames(rdpGroup);
        return rdpMembers.Contains(accountName) || rdpMembers.Contains(rawName);
    }

    public static bool TryAddToRemoteDesktopUsers(string accountName, out string? error)
    {
        return TryAddToLocalGroup(accountName, "S-1-5-32-555", "Remote Desktop Users", out error);
    }

    private static bool TryAddToLocalGroup(string accountName, string sidValue, string fallbackGroupName, out string? error)
    {
        error = null;
        var groupName = ResolveGroupName(sidValue, fallbackGroupName);
        var user = StripDomain(accountName);
        if (string.IsNullOrWhiteSpace(groupName) || string.IsNullOrWhiteSpace(user))
        {
            error = "无法确定目标账号或用户组名称。";
            return false;
        }

        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "net.exe",
                ArgumentList = { "localgroup", groupName, user, "/add" },
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (process is null)
            {
                error = "无法启动 net.exe 添加用户组。";
                return false;
            }

            process.WaitForExit(10000);
            if (process.ExitCode == 0)
                return true;

            var stderr = process.StandardError.ReadToEnd().Trim();
            var stdout = process.StandardOutput.ReadToEnd().Trim();
            error = !string.IsNullOrWhiteSpace(stderr) ? stderr : stdout;
            return false;
        }
        catch (Exception exception)
        {
            error = exception.GetBaseException().Message;
            return false;
        }
    }

    private static string StripDomain(string accountName)
    {
        var separator = accountName.IndexOf('\\');
        return separator >= 0 && separator < accountName.Length - 1
            ? accountName[(separator + 1)..]
            : accountName;
    }

    private static HashSet<string> GetLocalGroupMemberNames(string? groupName)
    {
        var members = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(groupName))
            return members;

        var resumeHandle = nint.Zero;
        int status;
        try
        {
            do
            {
                status = NetLocalGroupGetMembers(
                    null,
                    groupName,
                    2,
                    out var buffer,
                    MaxPreferredLength,
                    out var entriesRead,
                    out _,
                    ref resumeHandle);

                if (status is not (ErrorSuccess or ErrorMoreData) || buffer == nint.Zero)
                    break;

                try
                {
                    var itemSize = Marshal.SizeOf<LocalGroupMembersInfo2>();
                    for (var index = 0; index < entriesRead; index++)
                    {
                        var itemPtr = nint.Add(buffer, index * itemSize);
                        var info = Marshal.PtrToStructure<LocalGroupMembersInfo2>(itemPtr);
                        if (!string.IsNullOrWhiteSpace(info.DomainAndName))
                            members.Add(info.DomainAndName);
                    }
                }
                finally
                {
                    _ = NetApiBufferFree(buffer);
                }
            }
            while (status == ErrorMoreData);
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            return members;
        }

        return members;
    }

    private static string ResolveGroupName(string sidValue, string fallback)
    {
        try
        {
            var sid = new SecurityIdentifier(sidValue);
            var fullName = sid.Translate(typeof(NTAccount)).Value;
            var separator = fullName.IndexOf('\\');
            return separator >= 0 ? fullName[(separator + 1)..] : fullName;
        }
        catch
        {
            return fallback;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct UserInfo1
    {
        public string? Name;
        public string? Password;
        public uint PasswordAge;
        public uint Priv;
        public string? HomeDir;
        public string? Comment;
        public uint Flags;
        public string? ScriptPath;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct LocalGroupMembersInfo2
    {
        public nint Sid;
        public int SidUsage;
        public string? DomainAndName;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserEnum(
        string? servername,
        uint level,
        uint filter,
        out nint bufptr,
        uint prefmaxlen,
        out uint entriesread,
        out uint totalentries,
        ref uint resumeHandle);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetLocalGroupGetMembers(
        string? servername,
        string localgroupname,
        uint level,
        out nint bufptr,
        uint prefmaxlen,
        out uint entriesread,
        out uint totalentries,
        ref nint resumehandle);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(nint buffer);
}
