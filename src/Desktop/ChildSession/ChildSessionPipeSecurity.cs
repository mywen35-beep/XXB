using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;

namespace XXB.Desktop.ChildSession;

internal static class ChildSessionPipeSecurity
{
    public static NamedPipeServerStream CreateServerPipe(string pipeName, string? ownerSid = null)
    {
        var security = new PipeSecurity();

        if (WindowsIdentity.GetCurrent().User is { } currentUserSid)
            security.AddAccessRule(new PipeAccessRule(
                currentUserSid,
                PipeAccessRights.FullControl,
                AccessControlType.Allow));

        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        if (!string.IsNullOrWhiteSpace(ownerSid) &&
            TryParseSid(ownerSid, out var parsedOwnerSid) &&
            parsedOwnerSid != WindowsIdentity.GetCurrent().User)
        {
            security.AddAccessRule(new PipeAccessRule(
                parsedOwnerSid,
                PipeAccessRights.ReadWrite,
                AccessControlType.Allow));
        }

        return NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            0,
            0,
            security);
    }

    private static bool TryParseSid(string value, out SecurityIdentifier sid)
    {
        try
        {
            sid = new SecurityIdentifier(value);
            return true;
        }
        catch (ArgumentException)
        {
            sid = null!;
            return false;
        }
    }
}
