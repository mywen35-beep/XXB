using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using XXB.Desktop.Controls;
using XXB.Desktop.ChildSession;

namespace XXB.Desktop.Views;

public partial class ChildSessionWindow : WorkbenchWindow
{
    private const double RemoteDesktopAspectRatio = 16.0 / 9.0;

    private readonly DispatcherTimer statusTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer mouseCaptureStateTimer =
        new() { Interval = TimeSpan.FromMilliseconds(10) };
    private readonly MouseCursorCapture mouseCursorCapture = new();
    private readonly RdpActiveXHost? rdpHost;
    private readonly ChildSessionDataStore sessionData;
    private ChildSessionMouseInputClient? mouseInputClient;
    private string? mouseInputFailure;
    private bool mouseCaptureWarningReported;
    private DateTime? connectionStartedAt;
    private uint? connectedSessionId;
    private uint? xxbLaunchRequestedSessionId;
    private uint? gameLaunchRequestedSessionId;
    private uint? automaticLaunchAttemptedSessionId;
    private RdpActiveXEventArgs? lastRdpEvent;
    private RdpActiveXEventArgs? lastStatusInfo;
    private (string Status, bool CanConnect, bool CanStop, uint? SessionId)? publishedState;
    private uint? reportedConnectedSessionId;
    private uint? pendingLogoffSessionId;
    private int sessionGeneration;
    private bool closeAfterShutdown;
    private bool connectRequested;
    private bool launchInProgress;
    private bool rdpConnected;
    private bool rdpLoginComplete;
    private bool userStopRequested;
    private string? connectionFailure;
    private string? connectionNotice;
    private string? statusOverride;

    private const int DwmwaNcRenderingPolicy = 2;
    private const int DwmncrpEnabled = 2;

    internal event Action<string>? ActivityReported;
    internal event Action<string, bool, bool, uint?>? SessionStateChanged;

    public ChildSessionWindow(string parentDataDirectory)
    {
        InitializeComponent();
        sessionData = new ChildSessionDataStore(parentDataDirectory);
        try
        {
            rdpHost = new RdpActiveXHost();
            rdpHost.DiagnosticEvent += OnRdpDiagnosticEvent;
            RemoteDesktopSurface.Child = rdpHost;
        }
        catch (Exception error)
        {
            connectionFailure = $"桌面分身不可用：{error.GetBaseException().Message}";
        }

        statusTimer.Tick += (_, _) => RefreshConnectionStatus();
        mouseCaptureStateTimer.Tick += (_, _) => RefreshMouseCaptureState();
        Loaded += (_, _) =>
        {
            statusTimer.Start();
            UpdateMouseInput();
        };
        Activated += (_, _) => UpdateMouseInput();
        Deactivated += (_, _) => StopMouseInput();
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true)
                UpdateMouseInput();
            else
                StopMouseInput();
        };
        LocationChanged += (_, _) => RefreshMouseCursorCapture();
        RemoteDesktopSurface.SizeChanged += (_, _) => RefreshMouseCursorCapture();
        Closed += (_, _) =>
        {
            statusTimer.Stop();
            StopMouseInput();
            mouseCursorCapture.Dispose();
            if (rdpHost is not null)
                rdpHost.DiagnosticEvent -= OnRdpDiagnosticEvent;
            RemoteDesktopSurface.Child = null;
            rdpHost?.Dispose();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        var windowHandle = new WindowInteropHelper(this).Handle;
        var renderingPolicy = DwmncrpEnabled;
        _ = DwmSetWindowAttribute(windowHandle, DwmwaNcRenderingPolicy,
            ref renderingPolicy, sizeof(int));
    }

    private void OnRemoteDesktopViewportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var availableWidth = e.NewSize.Width;
        var availableHeight = e.NewSize.Height;
        if (availableWidth <= 0 || availableHeight <= 0)
            return;

        var width = Math.Min(availableWidth, availableHeight * RemoteDesktopAspectRatio);
        RemoteDesktopSurface.Width = width;
        RemoteDesktopSurface.Height = width / RemoteDesktopAspectRatio;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(RefreshMouseCursorCapture));
    }

    private void UpdateMouseInput()
    {
        var gamePath = sessionData.SelectedExecutablePath;
        if (!IsVisible
            || !IsActive
            || connectedSessionId is not { } sessionId
            || string.IsNullOrWhiteSpace(gamePath)
            || !File.Exists(gamePath))
        {
            StopMouseInput();
            return;
        }

        if (mouseInputClient?.IsTarget(sessionId, gamePath) == true)
        {
            mouseCaptureStateTimer.Start();
            return;
        }

        StopMouseInput();
        try
        {
            var client = new ChildSessionMouseInputClient(sessionId, gamePath);
            client.HandlingChanged += handled => OnMouseInputHandlingChanged(client, handled);
            client.FailureReported += message => OnMouseInputFailureReported(client, message);
            mouseInputClient = client;
            if (statusOverride == mouseInputFailure)
                statusOverride = null;
            mouseInputFailure = null;
            mouseCaptureWarningReported = false;
            mouseCaptureStateTimer.Start();
            client.Start();
        }
        catch (Exception error) when (
            error is ArgumentException or IOException or UnauthorizedAccessException)
        {
            ReportActivity($"无法启动分身相对鼠标输入：{error.GetBaseException().Message}");
        }
    }

    private void StopMouseInput()
    {
        mouseCaptureStateTimer.Stop();
        var client = mouseInputClient;
        mouseInputClient = null;
        client?.Dispose();
        mouseCursorCapture.Release();
        mouseCaptureWarningReported = false;
    }

    private void OnMouseInputHandlingChanged(ChildSessionMouseInputClient client, bool isHandling)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
        {
            if (!ReferenceEquals(mouseInputClient, client))
                return;
            if (isHandling && statusOverride == mouseInputFailure)
            {
                statusOverride = null;
                mouseInputFailure = null;
            }
            RefreshMouseCursorCapture();
        }));
    }

    private void OnMouseInputFailureReported(ChildSessionMouseInputClient client, string message)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (ReferenceEquals(mouseInputClient, client))
            {
                mouseInputFailure = message;
                statusOverride = message;
                ReportActivity(message);
                RefreshConnectionStatus();
            }
        }));
    }

    private void RefreshMouseCaptureState()
    {
        var client = mouseInputClient;
        if (client is null || !IsVisible || !IsActive)
        {
            mouseCursorCapture.Release();
            return;
        }

        var altPressed = IsAltPressed();
        client.SetPaused(altPressed);
        if (altPressed)
        {
            mouseCursorCapture.ReleaseTemporarily();
            return;
        }

        RefreshMouseCursorCapture();
    }

    private void RefreshMouseCursorCapture()
    {
        if (mouseInputClient is not { IsHandling: true } || !IsVisible || !IsActive)
        {
            mouseCursorCapture.Release();
            return;
        }

        if (!TryGetMouseCaptureBounds(out var bounds))
        {
            mouseCursorCapture.Release();
            return;
        }

        try
        {
            mouseCursorCapture.Capture(bounds);
            mouseCaptureWarningReported = false;
        }
        catch (Exception error) when (
            error is Win32Exception or ArgumentOutOfRangeException or InvalidOperationException)
        {
            mouseCursorCapture.Release();
            if (!mouseCaptureWarningReported)
            {
                mouseCaptureWarningReported = true;
                ReportActivity($"限制本地鼠标失败：{error.GetBaseException().Message}");
            }
        }
    }

    private bool TryGetMouseCaptureBounds(out MouseCaptureBounds bounds)
    {
        bounds = default;
        if (!RemoteDesktopSurface.IsLoaded
            || RemoteDesktopSurface.ActualWidth <= 0
            || RemoteDesktopSurface.ActualHeight <= 0)
        {
            return false;
        }

        try
        {
            var topLeft = RemoteDesktopSurface.PointToScreen(new Point(0, 0));
            var bottomRight = RemoteDesktopSurface.PointToScreen(
                new Point(RemoteDesktopSurface.ActualWidth, RemoteDesktopSurface.ActualHeight));
            bounds = new MouseCaptureBounds(
                (int)Math.Floor(topLeft.X),
                (int)Math.Floor(topLeft.Y),
                (int)Math.Ceiling(bottomRight.X),
                (int)Math.Ceiling(bottomRight.Y));
            return bounds.IsValid;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static bool IsAltPressed() =>
        (GetAsyncKeyState(0xA4) & 0x8000) != 0
        || (GetAsyncKeyState(0xA5) & 0x8000) != 0;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(
        nint windowHandle, int attribute, ref int attributeValue, int attributeSize);

    internal void Shutdown()
    {
        closeAfterShutdown = true;
        userStopRequested = true;
        var error = StopSession();
        Close();
        if (error is not null)
            MessageBox.Show(Application.Current?.MainWindow, error, "停止桌面分身",
                MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    internal void StopFromToolPage()
    {
        userStopRequested = true;
        var error = StopSession();
        connectionFailure = null;
        connectionNotice = null;
        statusOverride = error ?? "分身已停止。";
        ReportActivity(statusOverride);
        if (error is not null)
            MessageBox.Show(this, error, "停止桌面分身", MessageBoxButton.OK, MessageBoxImage.Error);
        RefreshConnectionStatus();
    }

    internal async Task<string?> LaunchXxbFromControlPageAsync()
    {
        if (rdpHost is null || connectedSessionId is not { } sessionId)
            return "请先连接桌面分身。";
        if (launchInProgress)
            return "当前正在启动程序，请稍后重试。";

        launchInProgress = true;
        try
        {
            var dataRoot = sessionData.PrepareChildStore();
            var command = CreateXxbLaunchCommand(dataRoot);
            await Task.Run(() => ChildSessionProcessLauncher.Launch(
                command.ExecutablePath, sessionId, command.Arguments));
            var message = $"已向子会话 {sessionId} 发送 XXB 启动请求。";
            ReportActivity(message);
            statusOverride = message;
            return null;
        }
        catch (Exception error)
        {
            var message = $"启动分身 XXB 失败：{error.Message}";
            ReportActivity(message);
            statusOverride = message;
            return message;
        }
        finally
        {
            launchInProgress = false;
            RefreshConnectionStatus();
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || closeAfterShutdown)
            return;

        e.Cancel = true;
        Hide();
    }

    internal void Connect()
    {
        if (GetPendingLogoffSessionId() is { } pendingSessionId)
        {
            var status = $"正在等待 Windows 结束上一轮子会话 {pendingSessionId}。";
            ReportActivity(status);
            PublishSessionState(status, canConnect: false, canStop: true);
            return;
        }

        if (rdpHost is null)
        {
            var failure = connectionFailure ?? "桌面分身远程桌面控件不可用。";
            ReportActivity(failure);
            PublishSessionState(failure, canConnect: true, canStop: false);
            return;
        }

        if (rdpConnected)
        {
            ReportActivity("桌面分身已经连接。");
            if (connectedSessionId is { } activeSessionId)
                LaunchConnectedPrograms(activeSessionId, retry: true);
            RefreshConnectionStatus();
            return;
        }

        if (connectRequested)
        {
            ReportActivity("桌面分身正在连接。");
            return;
        }

        try
        {
            sessionGeneration++;
            connectionFailure = null;
            connectionNotice = null;
            statusOverride = null;
            lastRdpEvent = null;
            lastStatusInfo = null;
            rdpConnected = false;
            rdpLoginComplete = false;
            userStopRequested = false;
            ChildSessionRuntime.EnsureRemoteDesktopConnectionsEnabled();
            ChildSessionRuntime.EnsureEnabled();
            connectionStartedAt = DateTime.UtcNow;
            connectRequested = true;
            ReportActivity("正在连接 Windows 子会话。");
            PublishSessionState("正在连接桌面分身…", canConnect: false, canStop: true);
            rdpHost.ConnectToChildSession(1920, 1080);
            RefreshConnectionStatus();
        }
        catch (Exception error)
        {
            connectionStartedAt = null;
            connectRequested = false;
            rdpConnected = false;
            var detail = error.GetBaseException();
            var message = error is InvalidOperationException { InnerException: System.Runtime.InteropServices.COMException }
                ? error.Message
                : detail is System.Runtime.InteropServices.COMException comError
                    ? $"{comError.Message} (HRESULT=0x{unchecked((uint)comError.ErrorCode):X8})"
                    : detail.Message;
            connectionFailure = detail is Win32Exception { NativeErrorCode: 5 }
                ? "启用 Windows 子会话需要管理员权限，请开启管理员启动并重启 XXB。"
                : $"连接失败：{message}";
            ReportActivity(connectionFailure);
            PublishSessionState(connectionFailure, canConnect: true, canStop: false);
            RefreshConnectionStatus();
        }
    }

    private static (string ExecutablePath, string[] Arguments) CreateXxbLaunchCommand(string dataRoot)
    {
        var arguments = new List<string>();
        var appHostPath = Path.Combine(AppContext.BaseDirectory, "XXB.exe");
        string executablePath;
        if (File.Exists(appHostPath))
        {
            executablePath = appHostPath;
        }
        else
        {
            executablePath = Environment.ProcessPath
                ?? throw new InvalidOperationException("无法确定 XXB 程序路径。");
            if (string.Equals(Path.GetFileNameWithoutExtension(executablePath), "dotnet",
                    StringComparison.OrdinalIgnoreCase))
            {
                var assemblyPath = Path.Combine(AppContext.BaseDirectory, "XXB.dll");
                if (!File.Exists(assemblyPath))
                    throw new FileNotFoundException("未找到 XXB 程序文件。", assemblyPath);
                arguments.Add(assemblyPath);
            }
        }

        arguments.Add("--child-session");
        arguments.Add("--data-root");
        arguments.Add(dataRoot);
        return (executablePath, arguments.ToArray());
    }

    private async void LaunchConnectedPrograms(uint sessionId, bool retry = false)
    {
        if (launchInProgress ||
            xxbLaunchRequestedSessionId == sessionId && gameLaunchRequestedSessionId == sessionId)
            return;

        if (!retry && automaticLaunchAttemptedSessionId == sessionId)
            return;

        automaticLaunchAttemptedSessionId = sessionId;
        launchInProgress = true;
        var generation = sessionGeneration;
        string launchStage = "XXB";
        try
        {
            if (xxbLaunchRequestedSessionId != sessionId)
            {
                statusOverride = $"正在向子会话 {sessionId} 发送 XXB 启动请求。";
                ReportActivity(statusOverride);
                RefreshConnectionStatus();
                var dataRoot = sessionData.PrepareChildStore();
                var command = CreateXxbLaunchCommand(dataRoot);
                await Task.Run(() => ChildSessionProcessLauncher.Launch(
                    command.ExecutablePath, sessionId, command.Arguments));
                if (generation != sessionGeneration || userStopRequested)
                    return;
                xxbLaunchRequestedSessionId = sessionId;
                ReportActivity($"已向子会话 {sessionId} 发送 XXB 启动请求。");
            }

            if (gameLaunchRequestedSessionId != sessionId)
            {
                launchStage = "游戏";
                var executablePath = sessionData.SelectedExecutablePath;
                if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
                    throw new FileNotFoundException("请先在桌面分身页选择有效的游戏程序。", executablePath);

                statusOverride = $"正在向子会话 {sessionId} 发送游戏启动请求。";
                ReportActivity(statusOverride);
                RefreshConnectionStatus();
                await Task.Run(() => ChildSessionProcessLauncher.Launch(executablePath, sessionId));
                if (generation != sessionGeneration || userStopRequested)
                    return;
                gameLaunchRequestedSessionId = sessionId;
                ReportActivity($"已向子会话 {sessionId} 发送游戏启动请求。");
            }

            if (generation == sessionGeneration && !userStopRequested)
                statusOverride = $"已按顺序向子会话 {sessionId} 发送 XXB 和游戏的启动请求。";
        }
        catch (Exception error)
        {
            if (generation != sessionGeneration || userStopRequested)
                return;

            statusOverride = $"启动{launchStage}失败：{error.Message}";
            ReportActivity(statusOverride);
        }
        finally
        {
            launchInProgress = false;
            if (generation == sessionGeneration)
                RefreshConnectionStatus();
        }
    }

    private void OnRdpDiagnosticEvent(object? sender, RdpActiveXEventArgs eventArgs)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        Dispatcher.BeginInvoke(new Action(() => HandleRdpDiagnosticEvent(eventArgs)));
    }

    private void HandleRdpDiagnosticEvent(RdpActiveXEventArgs eventArgs)
    {
        if (userStopRequested)
            return;

        if (!connectRequested && !rdpConnected)
            return;

        lastRdpEvent = eventArgs;
        if (eventArgs.Name == "OnStatusInfo")
            lastStatusInfo = eventArgs;

        if (eventArgs.IsTerminalFailure)
        {
            connectionStartedAt = null;
            connectRequested = false;
            rdpConnected = false;
            connectedSessionId = null;
            connectionNotice = null;
            statusOverride = null;
            var failure = eventArgs.Name == "OnDisconnected"
                ? $"RDP 连接已断开：{eventArgs.ToDiagnosticText()}"
                : $"连接失败：{eventArgs.ToDiagnosticText()}";
            if (lastStatusInfo is not null)
                failure += $"；断开前状态：{lastStatusInfo.ToDiagnosticText()}";
            var keyboardFilters = ChildSessionRuntime.GetKeyboardClassFilters()
                .Where(filter => !string.Equals(filter, "kbdclass", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (keyboardFilters.Length > 0)
                failure += $"；本机键盘类筛选器：{string.Join(", ", keyboardFilters)}";
            if (keyboardFilters.Contains("keyboard", StringComparer.OrdinalIgnoreCase))
                failure += "；系统日志显示 RDP 虚拟键盘启动失败，Interception 键盘过滤器可能冲突；请暂时停用该过滤器并重启 Windows 后重试";
            var cleanupError = StopSession();
            connectionFailure = cleanupError is null
                ? failure
                : $"{failure}；清理子会话时出错：{cleanupError}";
            ReportActivity(connectionFailure);
        }
        else if (eventArgs.Name == "OnLoginComplete")
        {
            rdpLoginComplete = true;
            connectionNotice = null;
            ReportActivity("Windows 子会话登录完成。");
        }
        else
        {
            connectionNotice = eventArgs.ToDiagnosticText();
            ReportActivity(connectionNotice);
        }

        RefreshConnectionStatus();
    }

    private string? StopSession()
    {
        StopMouseInput();
        sessionGeneration++;
        var sessionId = ChildSessionRuntime.GetChildSessionId();
        if (sessionId is { } pendingSession)
            pendingLogoffSessionId = pendingSession;
        connectionStartedAt = null;
        connectRequested = false;
        rdpConnected = false;
        rdpLoginComplete = false;
        connectedSessionId = null;
        reportedConnectedSessionId = null;
        xxbLaunchRequestedSessionId = null;
        gameLaunchRequestedSessionId = null;
        automaticLaunchAttemptedSessionId = null;

        var errors = new List<string>();
        try
        {
            rdpHost?.Disconnect();
        }
        catch (Exception error)
        {
            errors.Add($"断开远程桌面控件失败：{error.GetBaseException().Message}");
        }

        if (sessionId is { } id)
        {
            try
            {
                ChildSessionRuntime.Logoff(id);
            }
            catch (Exception error)
            {
                var detail = error.GetBaseException();
                var sessionAlreadyEnded = detail is Win32Exception { NativeErrorCode: 2 }
                    && ChildSessionRuntime.GetChildSessionId() != id;
                if (!sessionAlreadyEnded)
                {
                    var reason = detail is Win32Exception win32Error
                        ? $"Win32={win32Error.NativeErrorCode}, 0x{unchecked((uint)win32Error.NativeErrorCode):X8}: " +
                          new Win32Exception(win32Error.NativeErrorCode).Message
                        : detail.Message;
                    errors.Add($"无法注销子会话 {id}：{reason}");
                }
            }
        }
        return errors.Count == 0 ? null : string.Join(Environment.NewLine, errors);
    }

    private uint? GetPendingLogoffSessionId()
    {
        if (pendingLogoffSessionId is null)
            return null;

        var activeChildSessionId = ChildSessionRuntime.GetChildSessionId();
        if (activeChildSessionId is null)
            pendingLogoffSessionId = null;
        return activeChildSessionId;
    }

    internal static bool IsChildSessionReadyForLaunch(int connectedState, bool loginComplete, uint? sessionId) =>
        connectedState == 1 && loginComplete && sessionId is not null;

    private void RefreshConnectionStatus()
    {
        var state = rdpHost?.ConnectedState ?? 0;
        if (GetPendingLogoffSessionId() is { } pendingSessionId)
        {
            PublishSessionState($"正在等待 Windows 结束上一轮子会话 {pendingSessionId}。",
                canConnect: false, canStop: true);
            return;
        }

        if (userStopRequested)
        {
            var stoppedStatus = statusOverride ?? "分身已停止。";
            PublishSessionState(stoppedStatus, canConnect: true, canStop: false);
            return;
        }

        var availableSessionId = state == 1 && connectionFailure is null && rdpLoginComplete
            ? ChildSessionRuntime.GetChildSessionId()
            : null;
        connectedSessionId = IsChildSessionReadyForLaunch(state, rdpLoginComplete, availableSessionId)
            ? availableSessionId
            : null;
        UpdateMouseInput();
        var remoteDesktopConnected = state == 1 && connectionFailure is null;
        rdpConnected = remoteDesktopConnected;

        if (connectedSessionId is { } sessionId)
        {
            connectionStartedAt = null;
            connectRequested = false;
            connectionNotice = null;
            var status = statusOverride ?? $"已连接到子会话 {sessionId}";
            if (reportedConnectedSessionId != sessionId)
            {
                reportedConnectedSessionId = sessionId;
                ReportActivity($"已连接到 Windows 子会话 {sessionId}。");
            }
            PublishSessionState(status, canConnect: false, canStop: true);
            LaunchConnectedPrograms(sessionId);
            return;
        }

        if (connectRequested && connectionStartedAt is { } startedAt)
        {
            if (DateTime.UtcNow - startedAt > TimeSpan.FromMinutes(2))
            {
                var childSessionId = ChildSessionRuntime.GetChildSessionId(out var errorCode);
                var sessionDetail = childSessionId is { } id
                    ? $"Windows 子会话编号={id}"
                    : errorCode is { } code
                        ? $"WTSGetChildSessionId={code}（{new Win32Exception(code).Message}）"
                        : "Windows 尚未返回子会话编号";
                var eventDetail = lastRdpEvent is null
                    ? "未收到 RDP ActiveX 事件。"
                    : $"最后事件：{lastRdpEvent.ToDiagnosticText()}。";
                var stateReadDetail = rdpHost?.StateReadError is { } stateReadError
                    ? $"读取 Connected 失败：{stateReadError}。"
                    : "";
                var cleanupError = StopSession();
                connectionFailure = $"连接超时（RDP Connected={state}；{sessionDetail}）。{eventDetail}";
                if (stateReadDetail.Length > 0)
                    connectionFailure += stateReadDetail;
                if (cleanupError is not null)
                    connectionFailure += $" 清理子会话时出错：{cleanupError}";
                statusOverride = null;
                ReportActivity(connectionFailure);
                PublishSessionState(connectionFailure, canConnect: true, canStop: false);
            }
            else
                PublishSessionState(statusOverride ?? connectionNotice ?? "正在连接 Windows 子会话…",
                    canConnect: false, canStop: true);
            return;
        }

        if (remoteDesktopConnected)
        {
            var status = statusOverride ?? (rdpLoginComplete
                ? "桌面已登录，正在等待 Windows 子会话编号。"
                : "远程桌面已连接，正在等待 Windows 子会话登录完成。");
            PublishSessionState(status, canConnect: false, canStop: true);
            return;
        }

        var disconnectedStatus = state != 0
            ? connectionFailure ?? connectionNotice ?? statusOverride ?? $"远程桌面状态：{state}"
            : connectionFailure ?? connectionNotice ?? statusOverride ?? "尚未连接";
        PublishSessionState(disconnectedStatus, canConnect: true,
            canStop: ChildSessionRuntime.GetChildSessionId() is not null);
    }

    private void PublishSessionState(string status, bool canConnect, bool canStop)
    {
        var state = (status, canConnect, canStop, connectedSessionId);
        if (publishedState == state)
            return;

        publishedState = state;
        SessionStateChanged?.Invoke(status, canConnect, canStop, connectedSessionId);
    }

    private void ReportActivity(string message) => ActivityReported?.Invoke(message);
}
