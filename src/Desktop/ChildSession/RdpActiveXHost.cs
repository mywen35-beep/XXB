using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security;
using System.Windows.Forms;
using Microsoft.Win32;

namespace XXB.Desktop.ChildSession;

[ComVisible(true)]
[Guid("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6")]
[InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
public interface IMsTscAxEventsSink
{
    [DispId(1)]
    void OnConnecting();

    [DispId(2)]
    void OnConnected();

    [DispId(3)]
    void OnLoginComplete();

    [DispId(4)]
    void OnDisconnected(int reason);

    [DispId(10)]
    void OnFatalError(int errorCode);

    [DispId(11)]
    void OnWarning(int warningCode);

    [DispId(22)]
    void OnLogonError(int errorCode);

    [DispId(27)]
    void OnStatusInfo(uint statusCode);

    [DispId(28)]
    void OnServiceMessageReceived([MarshalAs(UnmanagedType.BStr)] string message);
}

internal sealed class RdpActiveXHost : AxHost
{
    private const int DefaultRdpPort = 3389;
    private const string RdpTcpRegistryPath =
        @"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp";
    private static readonly Guid EventsInterfaceId = new("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6");
    private static readonly string[] ProgIds =
    [
        "MsTscAx.MsRdpClient10NotSafeForScripting",
        "MsTscAx.MsRdpClient9NotSafeForScripting",
        "MsTscAx.MsRdpClient8NotSafeForScripting"
    ];

    private static readonly string[] ClassIds =
    [
        "A0C63C30-F08D-4AB4-907C-34905D770C7D",
        "8B918B82-7985-4C24-89DF-C33AD2BBFBCD",
        "A3BC03A0-041D-42E3-AD22-882B7865C9C5"
    ];

    private IConnectionPoint? eventConnectionPoint;
    private int eventCookie;
    private bool eventsAttached;
    private RdpEventSink? eventSink;

    public RdpActiveXHost() : base(ResolveControlClassId())
    {
        Dock = DockStyle.Fill;
    }

    public event EventHandler<RdpActiveXEventArgs>? DiagnosticEvent;

    public string? StateReadError { get; private set; }

    public int ConnectedState
    {
        get
        {
            try
            {
                if (GetOcx() is not { } control)
                {
                    StateReadError = null;
                    return 0;
                }

                var state = Convert.ToInt32(GetProperty(control, "Connected"));
                StateReadError = null;
                return state;
            }
            catch (Exception error)
            {
                var detail = error.GetBaseException();
                StateReadError = detail is COMException comError
                    ? $"{detail.Message} (HRESULT=0x{unchecked((uint)comError.ErrorCode):X8})"
                    : detail.Message;
                return 0;
            }
        }
    }

    public void ConnectToChildSession(
        int width,
        int height,
        bool promptForAccount = false,
        string? accountName = null,
        string? password = null)
    {
        CreateControl();
        var control = GetOcx() ?? throw new InvalidOperationException("RDP 控件尚未初始化。");
        AttachEvents(control);
        if (control is not IMsRdpExtendedSettings extendedSettings)
            throw new InvalidOperationException("当前 RDP 控件不支持 Windows 子会话。");

        SetProperty(control, "Server", "localhost");
        SetProperty(control, "DesktopWidth", width);
        SetProperty(control, "DesktopHeight", height);
        SetProperty(control, "ColorDepth", 32);

        var advancedSettings = GetProperty(control, "AdvancedSettings7")
            ?? throw new InvalidOperationException("RDP ActiveX 未返回 AdvancedSettings7。");
        SetProperty(advancedSettings, "RDPPort", GetConfiguredRdpPort());
        SetProperty(advancedSettings, "EnableCredSspSupport", true);
        SetProperty(advancedSettings, "SmartSizing", true);

        if (promptForAccount)
        {
            // 预填用户选择的账号，并禁止静默委托当前账号凭据。
            if (!string.IsNullOrWhiteSpace(accountName))
            {
                var trimmed = accountName.Trim();
                var separator = trimmed.IndexOf('\\');
                if (separator > 0 && separator < trimmed.Length - 1)
                {
                    SetProperty(control, "Domain", trimmed[..separator]);
                    SetProperty(control, "UserName", trimmed[(separator + 1)..]);
                }
                else
                {
                    SetProperty(control, "UserName", trimmed);
                }
            }

            if (!string.IsNullOrEmpty(password))
            {
                // 提供了目标账号密码（仅驻留内存，不写入磁盘或日志）：
                // 不要设置 DisableCredentialsDelegation=true，否则 mstscax 会丢弃 ClearTextPassword 并强制弹出登录页。
                SetProperty(advancedSettings, "ClearTextPassword", password);
                object disableDelegation = false;
                extendedSettings.SetProperty("DisableCredentialsDelegation", ref disableDelegation);
            }
            else
            {
                // 未提供密码：不把当前登录用户的凭据静默委托给子会话，改由 Windows 弹出登录页以便切换账号。
                object disableDelegation = true;
                extendedSettings.SetProperty("DisableCredentialsDelegation", ref disableDelegation);
            }
        }

        object enableChildSession = true;
        extendedSettings.SetProperty("ConnectToChildSession", ref enableChildSession);
        Invoke(control, "Connect");
    }

    public void Disconnect()
    {
        var control = GetOcx();
        if (control is null)
            return;
        if (ConnectedState != 0)
            Invoke(control, "Disconnect");
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            DetachEvents();
        base.Dispose(disposing);
    }

    private void AttachEvents(object control)
    {
        if (eventsAttached)
            return;

        if (control is not IConnectionPointContainer connectionPointContainer)
            throw new InvalidOperationException("RDP 控件不支持连接事件通知。");

        var interfaceId = EventsInterfaceId;
        IConnectionPoint? connectionPoint;
        try
        {
            connectionPointContainer.FindConnectionPoint(ref interfaceId, out connectionPoint);
        }
        catch (COMException error)
        {
            throw CreateEventConnectionException("查找事件接口", error);
        }

        if (connectionPoint is null)
            throw new InvalidOperationException("RDP 控件未提供连接事件接口。");

        var sink = new RdpEventSink(this);
        int cookie;
        try
        {
            connectionPoint.Advise(sink, out cookie);
        }
        catch (COMException error)
        {
            throw CreateEventConnectionException("注册事件接收器", error);
        }

        eventConnectionPoint = connectionPoint;
        eventSink = sink;
        eventCookie = cookie;
        eventsAttached = true;
    }

    private static InvalidOperationException CreateEventConnectionException(
        string stage,
        COMException error) =>
        new($"RDP ActiveX 在{stage}时失败：{error.Message} (HRESULT=0x{unchecked((uint)error.ErrorCode):X8})", error);

    private void DetachEvents()
    {
        var connectionPoint = eventConnectionPoint;
        var cookie = eventCookie;
        var wasAttached = eventsAttached;
        eventConnectionPoint = null;
        eventSink = null;
        eventCookie = 0;
        eventsAttached = false;
        if (connectionPoint is null || !wasAttached)
            return;

        try
        {
            connectionPoint.Unadvise(cookie);
        }
        catch
        {
        }
    }

    private void OnDisconnected(int reason)
    {
        var control = GetOcx();
        var description = control is null ? null : GetDisconnectDescription(control, reason);
        PublishEvent("OnDisconnected", FormatCode(reason), description, isTerminalFailure: true);
    }

    private void OnFatalError(int errorCode) =>
        PublishEvent("OnFatalError", FormatCode(errorCode), null, isTerminalFailure: true);

    private void OnStatusInfo(uint statusCode)
    {
        var control = GetOcx();
        var description = control is null ? null : GetStatusText(control, statusCode);
        PublishEvent("OnStatusInfo", FormatCode(statusCode), description, isTerminalFailure: false);
    }

    private void OnLogonError(int errorCode)
    {
        var (description, isTerminalFailure) = DescribeLogonError(errorCode);
        PublishEvent("OnLogonError", FormatCode(errorCode), description, isTerminalFailure);
    }

    private void OnWarning(int warningCode) =>
        PublishEvent("OnWarning", FormatCode(warningCode), null, isTerminalFailure: false);

    private void OnServiceMessageReceived(string message) =>
        PublishEvent("OnServiceMessageReceived", null, message, isTerminalFailure: false);

    private void PublishEvent(string name, string? code, string? description, bool isTerminalFailure) =>
        DiagnosticEvent?.Invoke(this, new RdpActiveXEventArgs(name, code, description, isTerminalFailure));

    private static string? GetDisconnectDescription(object control, int reason)
    {
        uint extendedReason = 0;
        try
        {
            extendedReason = Convert.ToUInt32(GetProperty(control, "ExtendedDisconnectReason"));
        }
        catch
        {
        }

        if (reason == 2 && extendedReason == 0)
            return "远端用户请求断开连接（RDP 断开原因代码，不是 Win32 错误）";

        try
        {
            var description = control.GetType().InvokeMember(
                "GetErrorDescription",
                BindingFlags.InvokeMethod,
                null,
                control,
                [reason, unchecked((int)extendedReason)]) as string;
            if (!string.IsNullOrWhiteSpace(description))
                return $"{description} (ExtendedDisconnectReason={extendedReason})";
        }
        catch
        {
        }

        return extendedReason == 0 ? null : $"ExtendedDisconnectReason={extendedReason}";
    }

    private static (string? Description, bool IsTerminalFailure) DescribeLogonError(int errorCode)
    {
        var description = errorCode switch
        {
            -7 => "Windows 正在显示“断开连接被拒绝”提示。",
            -6 => "Windows 正在显示“没有登录权限”提示。",
            -5 => "Windows 正在显示会话冲突提示。",
            -4 => "Windows 正在显示重新连接提示。",
            -3 => "Windows 正在结束登录。",
            -2 => "Windows 正在继续登录。",
            -1 => "用户访问被拒绝。",
            0 => "登录凭据无效。",
            1 => "密码已过期，需要更新。",
            2 => "登录或登录后发生错误。",
            3 => "远程桌面客户端正在显示登录提示。",
            unchecked((int)0xC000006E) => "用户帐户受到限制。",
            unchecked((int)0xC000006D) => "用户名或身份验证信息无效。",
            unchecked((int)0xC0000224) => "密码已过期，需要更新。",
            _ => null
        };
        var isTerminalFailure = errorCode is not (-2 or -4 or -5 or -6 or -7 or 3);
        return (description, isTerminalFailure);
    }

    private static string FormatCode(int code) =>
        $"{code} (0x{unchecked((uint)code):X8})";

    private static string FormatCode(uint code) =>
        $"{code} (0x{code:X8})";

    private static string? GetStatusText(object control, uint statusCode)
    {
        try
        {
            return control.GetType().InvokeMember(
                "GetStatusText",
                BindingFlags.InvokeMethod,
                null,
                control,
                [unchecked((int)statusCode)]) as string;
        }
        catch
        {
            return null;
        }
    }

    private static int GetConfiguredRdpPort()
    {
        try
        {
            using var localMachine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var rdpTcpKey = localMachine.OpenSubKey(RdpTcpRegistryPath);
            var configuredPort = rdpTcpKey?.GetValue("PortNumber");
            return configuredPort is int port and > 0 and <= ushort.MaxValue
                ? port
                : DefaultRdpPort;
        }
        catch (Exception error) when (error is SecurityException or UnauthorizedAccessException or IOException)
        {
            return DefaultRdpPort;
        }
    }

    private static string ResolveControlClassId()
    {
        foreach (var progId in ProgIds)
        {
            var controlType = Type.GetTypeFromProgID(progId);
            if (controlType is not null)
                return controlType.GUID.ToString("B");
        }

        foreach (var classId in ClassIds)
        {
            using var classKey = Registry.ClassesRoot.OpenSubKey($@"CLSID\{{{classId}}}");
            using var controlKey = classKey?.OpenSubKey("Control");
            using var serverKey = classKey?.OpenSubKey("InprocServer32");
            if (controlKey is not null &&
                serverKey?.GetValue(null) is string serverPath &&
                File.Exists(serverPath))
            {
                return $"{{{classId}}}";
            }
        }

        throw new InvalidOperationException("未找到 Microsoft Remote Desktop ActiveX 控件。");
    }

    private static object? GetProperty(object control, string name) =>
        control.GetType().InvokeMember(name, BindingFlags.GetProperty, null, control, null);

    private static void SetProperty(object control, string name, object value) =>
        control.GetType().InvokeMember(name, BindingFlags.SetProperty, null, control, [value]);

    private static void Invoke(object control, string name) =>
        control.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, control, null);

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    private sealed class RdpEventSink(RdpActiveXHost host) : IMsTscAxEventsSink
    {
        public void OnConnecting() =>
            host.PublishEvent("OnConnecting", null, null, isTerminalFailure: false);

        public void OnConnected() =>
            host.PublishEvent("OnConnected", null, null, isTerminalFailure: false);

        public void OnLoginComplete() =>
            host.PublishEvent("OnLoginComplete", null, null, isTerminalFailure: false);

        public void OnDisconnected(int reason) => host.OnDisconnected(reason);

        public void OnFatalError(int errorCode) => host.OnFatalError(errorCode);

        public void OnWarning(int warningCode) => host.OnWarning(warningCode);

        public void OnStatusInfo(uint statusCode) => host.OnStatusInfo(statusCode);

        public void OnLogonError(int errorCode) => host.OnLogonError(errorCode);

        public void OnServiceMessageReceived(string message) =>
            host.OnServiceMessageReceived(message);
    }

    [ComImport]
    [Guid("302D8188-0052-4807-806A-362B628F9AC5")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMsRdpExtendedSettings
    {
        void SetProperty(
            [In, MarshalAs(UnmanagedType.BStr)] string name,
            [In, MarshalAs(UnmanagedType.Struct)] ref object value);

        [return: MarshalAs(UnmanagedType.Struct)]
        object GetProperty([In, MarshalAs(UnmanagedType.BStr)] string name);
    }
}

internal sealed class RdpActiveXEventArgs(
    string name,
    string? code,
    string? description,
    bool isTerminalFailure) : EventArgs
{
    public string Name { get; } = name;

    public bool IsTerminalFailure { get; } = isTerminalFailure;

    public string ToDiagnosticText()
    {
        var codeText = code is null ? "" : $" code={code}";
        var descriptionText = string.IsNullOrWhiteSpace(description) ? "" : $"：{description}";
        return $"{Name}{codeText}{descriptionText}";
    }
}
