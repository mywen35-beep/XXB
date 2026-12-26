using System.Runtime.InteropServices;

namespace XXB.Windows.Audio;

internal static class ProcessPlaybackVolume
{
    private static readonly Guid DeviceEnumeratorClass = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private const int Render = 0;
    private const uint ActiveDevice = 1;
    private const uint InProcessServer = 1;
    private const int NotSystemSoundsSession = 1;

    internal static bool TrySetCurrentProcessVolume(int percent)
    {
        var level = Math.Clamp(percent, 0, 100) / 100f;
        var processId = (uint)Environment.ProcessId;
        IMMDeviceEnumerator? devices = null;
        IMMDeviceCollection? endpoints = null;
        try
        {
            var type = Type.GetTypeFromCLSID(DeviceEnumeratorClass, throwOnError: true)!;
            devices = (IMMDeviceEnumerator)Activator.CreateInstance(type)!;
            if (devices.EnumAudioEndpoints(Render, ActiveDevice, out endpoints) < 0 ||
                endpoints.GetCount(out var count) < 0)
                return false;

            var applied = false;
            for (uint index = 0; index < count; index++)
            {
                if (endpoints.Item(index, out var device) < 0)
                    continue;
                try
                {
                    applied |= TrySetEndpointSessions(device, processId, level);
                }
                finally
                {
                    Release(device);
                }
            }
            return applied;
        }
        catch (Exception error) when (error is COMException or InvalidCastException)
        {
            return false;
        }
        finally
        {
            Release(endpoints);
            Release(devices);
        }
    }

    private static bool TrySetEndpointSessions(IMMDevice device, uint processId, float level)
    {
        var managerId = typeof(IAudioSessionManager2).GUID;
        if (device.Activate(in managerId, InProcessServer, IntPtr.Zero, out var service) < 0)
            return false;

        IAudioSessionEnumerator? sessions = null;
        try
        {
            if (service is not IAudioSessionManager2 manager ||
                manager.GetSessionEnumerator(out sessions) < 0 ||
                sessions.GetCount(out var count) < 0)
                return false;

            var applied = false;
            for (var index = 0; index < count; index++)
            {
                if (sessions.GetSession(index, out var session) < 0)
                    continue;
                try
                {
                    // A positive GetProcessId result can identify only the first owner of a shared session.
                    if (session is not IAudioSessionControl2 control ||
                        control.GetProcessId(out var owner) != 0 || owner != processId ||
                        control.IsSystemSoundsSession() != NotSystemSoundsSession ||
                        session is not ISimpleAudioVolume volume ||
                        volume.GetMasterVolume(out var currentLevel) < 0)
                        continue;

                    applied |= Math.Abs(currentLevel - level) < 0.0001f ||
                        volume.SetMasterVolume(level, IntPtr.Zero) >= 0;
                }
                finally
                {
                    Release(session);
                }
            }
            return applied;
        }
        finally
        {
            Release(sessions);
            Release(service);
        }
    }

    private static void Release(object? value)
    {
        if (value is not null)
            Marshal.ReleaseComObject(value);
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint stateMask, out IMMDeviceCollection devices);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(in Guid interfaceId, uint classContext, IntPtr parameters,
            [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr sessionGuid, uint flags, out IntPtr sessionControl);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr sessionGuid, uint flags, out IntPtr volume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName(out IntPtr name);
        [PreserveSig] int SetDisplayName(IntPtr name, IntPtr context);
        [PreserveSig] int GetIconPath(out IntPtr path);
        [PreserveSig] int SetIconPath(IntPtr path, IntPtr context);
        [PreserveSig] int GetGroupingParam(out Guid grouping);
        [PreserveSig] int SetGroupingParam(in Guid grouping, IntPtr context);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr notification);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr notification);
        [PreserveSig] int GetSessionIdentifier(out IntPtr identifier);
        [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr identifier);
        [PreserveSig] int GetProcessId(out uint processId);
        [PreserveSig] int IsSystemSoundsSession();
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float level, IntPtr eventContext);
        [PreserveSig] int GetMasterVolume(out float level);
    }
}
