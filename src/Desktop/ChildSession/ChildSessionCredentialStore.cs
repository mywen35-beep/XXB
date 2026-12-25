using System.Runtime.InteropServices;
using System.Text;

namespace XXB.Desktop.ChildSession;

internal static class ChildSessionCredentialStore
{
    private const uint CredTypeGeneric = 1;
    private const uint CredPersistLocalMachine = 2;
    private const string TargetPrefix = "XXB:ChildSession:";

    public static bool HasPassword(string? accountName)
    {
        if (string.IsNullOrWhiteSpace(accountName))
            return false;

        var target = GetTargetName(accountName);
        if (!CredReadW(target, CredTypeGeneric, 0, out var credentialPtr))
            return false;

        CredFree(credentialPtr);
        return true;
    }

    public static string? ReadPassword(string? accountName)
    {
        if (string.IsNullOrWhiteSpace(accountName))
            return null;

        var target = GetTargetName(accountName);
        if (!CredReadW(target, CredTypeGeneric, 0, out var credentialPtr))
            return null;

        try
        {
            var credential = Marshal.PtrToStructure<NativeCredential>(credentialPtr);
            if (credential.CredentialBlob == nint.Zero || credential.CredentialBlobSize == 0)
                return null;

            return Marshal.PtrToStringUni(
                credential.CredentialBlob,
                checked((int)(credential.CredentialBlobSize / sizeof(char))));
        }
        finally
        {
            CredFree(credentialPtr);
        }
    }

    public static void SavePassword(string accountName, string password)
    {
        if (string.IsNullOrWhiteSpace(accountName) || string.IsNullOrEmpty(password))
            return;

        var target = GetTargetName(accountName);
        var secretBytes = Encoding.Unicode.GetBytes(password);
        var secretPtr = Marshal.AllocCoTaskMem(secretBytes.Length);
        try
        {
            Marshal.Copy(secretBytes, 0, secretPtr, secretBytes.Length);
            var credential = new NativeCredential
            {
                Type = CredTypeGeneric,
                TargetName = target,
                UserName = accountName.Trim(),
                CredentialBlobSize = (uint)secretBytes.Length,
                CredentialBlob = secretPtr,
                Persist = CredPersistLocalMachine
            };

            _ = CredWriteW(ref credential, 0);
        }
        finally
        {
            Array.Clear(secretBytes);
            Marshal.FreeCoTaskMem(secretPtr);
        }
    }

    public static void DeletePassword(string? accountName)
    {
        if (string.IsNullOrWhiteSpace(accountName))
            return;

        _ = CredDeleteW(GetTargetName(accountName), CredTypeGeneric, 0);
    }

    private static string GetTargetName(string accountName) =>
        $"{TargetPrefix}{accountName.Trim().ToUpperInvariant()}";

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        public string? TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public nint CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public nint Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredReadW(
        string target,
        uint type,
        uint reservedFlag,
        out nint credentialPtr);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWriteW(
        ref NativeCredential userCredential,
        uint flags);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDeleteW(
        string target,
        uint type,
        uint flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(nint buffer);
}
