using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Threading;
using XXB.Desktop.Session;
using XXB.Windows.Input;

namespace XXB.Desktop.ChildSession;

internal static class ChildSessionMouseInputPipe
{
    private const string PipePrefix = "XXB.ChildMouseInput.";

    public static string GetPipeName(uint sessionId) => $"{PipePrefix}{sessionId}";
}

internal sealed class ChildSessionMouseInputServer : IDisposable
{
    private const int MaximumGamePathLength = 32768;
    private static readonly TimeSpan CreationFailureReportInterval = TimeSpan.FromSeconds(5);

    private readonly uint sessionId;
    private readonly string? ownerSid;
    private readonly Action<LogLevel, string> report;
    private readonly CancellationTokenSource cancellation = new();
    private readonly Task serverTask;

    public ChildSessionMouseInputServer(uint sessionId, string? ownerSid, Action<LogLevel, string> report)
    {
        this.sessionId = sessionId;
        this.ownerSid = ownerSid;
        this.report = report;
        serverTask = Task.Run(() => ServeAsync(cancellation.Token));
    }

    private async Task ServeAsync(CancellationToken cancellationToken)
    {
        var pipeName = ChildSessionMouseInputPipe.GetPipeName(sessionId);
        var listeningReported = false;
        var lastCreationFailureAt = 0L;
        while (!cancellationToken.IsCancellationRequested)
        {
            var creatingPipe = true;
            try
            {
                using var pipe = ChildSessionPipeSecurity.CreateServerPipe(pipeName, ownerSid);
                creatingPipe = false;
                if (!listeningReported || lastCreationFailureAt != 0)
                {
                    report(LogLevel.Normal, $"管道 {pipeName} 已创建，等待主端连接。");
                    listeningReported = true;
                    lastCreationFailureAt = 0;
                }
                await pipe.WaitForConnectionAsync(cancellationToken);

                var gamePath = await ReadGamePathAsync(pipe, cancellationToken);
                if (gamePath is null)
                {
                    await pipe.WriteAsync(new byte[] { 0, 0 }, cancellationToken);
                    continue;
                }

                var target = new ForegroundGameTarget(sessionId, gamePath);
                var handshake = new byte[] { 1, target.IsActive() ? (byte)1 : (byte)0 };
                await pipe.WriteAsync(handshake, cancellationToken);
                await pipe.FlushAsync(cancellationToken);

                var packet = new byte[sizeof(int) * 2];
                var response = new byte[sizeof(int) + 1];
                while (pipe.IsConnected && !cancellationToken.IsCancellationRequested)
                {
                    await pipe.ReadExactlyAsync(packet, cancellationToken);
                    var deltaX = BinaryPrimitives.ReadInt32LittleEndian(packet);
                    var deltaY = BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(sizeof(int)));
                    var status = (byte)0;
                    var errorCode = 0;
                    if (!target.IsActive())
                    {
                        status = 3;
                    }
                    else
                    {
                        errorCode = deltaX == 0 && deltaY == 0
                            ? 0
                            : FishingInput.MoveRelativeMouse(deltaX, deltaY);
                        status = errorCode == 0 ? (byte)1 : (byte)2;
                    }
                    response[0] = status;
                    BinaryPrimitives.WriteInt32LittleEndian(response.AsSpan(1), errorCode);
                    await pipe.WriteAsync(response, cancellationToken);
                    await pipe.FlushAsync(cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error) when (
                error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException
                || (creatingPipe && error is (SecurityException or Win32Exception)))
            {
                if (creatingPipe)
                    ReportCreationFailure(error);
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }

        void ReportCreationFailure(Exception error)
        {
            var now = Stopwatch.GetTimestamp();
            if (lastCreationFailureAt != 0
                && Stopwatch.GetElapsedTime(lastCreationFailureAt, now) < CreationFailureReportInterval)
                return;

            lastCreationFailureAt = now;
            var detail = error.GetBaseException();
            report(LogLevel.Warning,
                $"创建管道 {pipeName} 失败，将重试：{detail.GetType().Name} (0x{detail.HResult:X8}) {detail.Message}");
        }
    }

    private static async Task<string?> ReadGamePathAsync(
        Stream pipe,
        CancellationToken cancellationToken)
    {
        var lengthBuffer = new byte[sizeof(int)];
        await pipe.ReadExactlyAsync(lengthBuffer, cancellationToken);
        var length = BinaryPrimitives.ReadInt32LittleEndian(lengthBuffer);
        if (length is <= 0 or > MaximumGamePathLength)
            return null;

        var pathBuffer = new byte[length];
        await pipe.ReadExactlyAsync(pathBuffer, cancellationToken);
        var path = Encoding.UTF8.GetString(pathBuffer);
        if (path.Contains('\0') || !Path.IsPathFullyQualified(path) || !File.Exists(path))
            return null;

        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        cancellation.Cancel();
        try
        {
            serverTask.Wait(TimeSpan.FromSeconds(1));
        }
        catch (AggregateException)
        {
        }
        cancellation.Dispose();
    }

    private sealed class ForegroundGameTarget(uint sessionId, string expectedPath)
    {
        private const string PetitPlanetWindowTitle = "星布谷地";

        private readonly int ownProcessId = Environment.ProcessId;
        private readonly StringBuilder? windowTitle =
            string.Equals(Path.GetFileName(expectedPath), "PetitPlanet.exe", StringComparison.OrdinalIgnoreCase)
                ? new StringBuilder(PetitPlanetWindowTitle.Length + 2)
                : null;
        private uint cachedProcessId;
        private string? cachedImagePath;
        private long lastValidatedAt;

        public bool IsActive()
        {
            var window = GetForegroundWindow();
            if (window == nint.Zero || GetWindowThreadProcessId(window, out var processId) == 0)
                return false;

            if (processId == 0 || processId == ownProcessId)
                return false;

            if (windowTitle is not null)
            {
                return GetWindowText(window, windowTitle, windowTitle.Capacity) == PetitPlanetWindowTitle.Length
                       && string.Equals(windowTitle.ToString(), PetitPlanetWindowTitle, StringComparison.Ordinal);
            }

            var now = Stopwatch.GetTimestamp();
            if (processId != cachedProcessId
                || Stopwatch.GetElapsedTime(lastValidatedAt, now) > TimeSpan.FromMilliseconds(500))
            {
                cachedProcessId = processId;
                cachedImagePath = null;
                lastValidatedAt = now;
                try
                {
                    using var process = Process.GetProcessById(checked((int)processId));
                    if (process.SessionId != sessionId)
                        return false;
                    cachedImagePath = process.MainModule?.FileName;
                }
                catch (Exception error) when (
                    error is ArgumentException
                        or InvalidOperationException
                        or NotSupportedException
                        or Win32Exception)
                {
                    return false;
                }
            }

            return cachedImagePath is not null
                   && string.Equals(cachedImagePath, expectedPath, StringComparison.OrdinalIgnoreCase);
        }
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint window, StringBuilder text, int maximumLength);
}

internal sealed class ChildSessionMouseInputClient : IDisposable
{
    private const int PipeConnectTimeoutMilliseconds = 500;
    private static readonly TimeSpan SampleInterval = TimeSpan.FromMilliseconds(8);
    private static readonly TimeSpan StateInterval = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan PipeOperationTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan DiagnosticReportInterval = TimeSpan.FromSeconds(5);
    private const int MaximumGamePathLength = 32768;

    private readonly uint sessionId;
    private readonly string gamePath;
    private readonly CancellationTokenSource cancellation = new();
    private Task? runTask;
    private long pendingX;
    private long pendingY;
    private int paused;
    private int handling;
    private int started;
    private int disposed;
    private int lastReportedInputErrorCode = int.MinValue;
    private long lastDiagnosticReportedAt;
    private int suppressedDiagnosticCount;

    public ChildSessionMouseInputClient(uint sessionId, string gamePath)
    {
        this.sessionId = sessionId;
        this.gamePath = Path.GetFullPath(gamePath);
    }

    public event Action<bool>? HandlingChanged;
    public event Action<string>? FailureReported;
    public event Action<string>? DiagnosticReported;

    public bool IsHandling => Volatile.Read(ref handling) != 0;

    public bool IsTarget(uint targetSessionId, string targetGamePath) =>
        sessionId == targetSessionId
        && string.Equals(gamePath, Path.GetFullPath(targetGamePath), StringComparison.OrdinalIgnoreCase);

    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (Interlocked.Exchange(ref started, 1) != 0)
            return;
        runTask = Task.Run(() => RunAsync(cancellation.Token));
    }

    public void SetPaused(bool value)
    {
        Interlocked.Exchange(ref paused, value ? 1 : 0);
        if (value)
        {
            Interlocked.Exchange(ref pendingX, 0);
            Interlocked.Exchange(ref pendingY, 0);
            SetHandling(false);
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var stage = "连接管道";
            try
            {
                using var pipe = new NamedPipeClientStream(
                    ".",
                    ChildSessionMouseInputPipe.GetPipeName(sessionId),
                    PipeDirection.InOut,
                    PipeOptions.Asynchronous);
                await pipe.ConnectAsync(PipeConnectTimeoutMilliseconds, cancellationToken);

                stage = "握手";
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    timeout.CancelAfter(PipeOperationTimeout);
                    if (!await SendHandshakeAsync(pipe, timeout.Token))
                        throw new InvalidDataException("子会话未接受所选游戏或游戏不在前台。");
                }

                using var monitor = new RawInputMouseMonitor(OnMouseMovement);
                try
                {
                    monitor.Start();
                }
                catch (Exception error)
                {
                    SetHandling(false);
                    FailureReported?.Invoke($"启动 Raw Input 鼠标监听失败：{error.GetBaseException().Message}");
                    return;
                }

                stage = "传输位移";
                if (!await ForwardMovementAsync(pipe, cancellationToken))
                    return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error) when (error is TimeoutException or OperationCanceledException)
            {
                SetHandling(false);
                ReportDiagnostic($"分身鼠标输入通道{stage}超时（会话 {sessionId}），将尝试重连。");
            }
            catch (Exception error) when (
                error is IOException
                    or UnauthorizedAccessException
                    or InvalidDataException
                    or InvalidOperationException
                    or Win32Exception)
            {
                SetHandling(false);
                var detail = error.GetBaseException();
                ReportDiagnostic(
                    $"分身鼠标输入通道{stage}失败（会话 {sessionId}），将尝试重连："
                    + $"{detail.GetType().Name} (0x{detail.HResult:X8}) {detail.Message}");
            }

            try
            {
                await Task.Delay(ReconnectDelay, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }

        SetHandling(false);
    }

    private async Task<bool> SendHandshakeAsync(
        Stream pipe,
        CancellationToken cancellationToken)
    {
        var pathBytes = Encoding.UTF8.GetBytes(gamePath);
        if (pathBytes.Length is <= 0 or > MaximumGamePathLength)
            throw new InvalidDataException("游戏程序路径长度无效。");

        var length = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(length, pathBytes.Length);
        await pipe.WriteAsync(length, cancellationToken);
        await pipe.WriteAsync(pathBytes, cancellationToken);
        await pipe.FlushAsync(cancellationToken);

        var response = new byte[2];
        await pipe.ReadExactlyAsync(response, cancellationToken);
        if (response[0] == 1 && response[1] == 0)
        {
            ReportDiagnostic("分身当前前台窗口不是所选游戏，鼠标输入通道未启用。");
            return false;
        }
        if (response[0] != 1 || response[1] > 1)
            return false;

        Interlocked.Exchange(ref lastReportedInputErrorCode, int.MinValue);
        Interlocked.Exchange(ref lastDiagnosticReportedAt, 0);
        Interlocked.Exchange(ref suppressedDiagnosticCount, 0);
        SetHandling(response[1] == 1);
        return true;
    }

    private void ReportDiagnostic(string message)
    {
        var now = Stopwatch.GetTimestamp();
        var previous = Interlocked.Read(ref lastDiagnosticReportedAt);
        if (previous != 0 && Stopwatch.GetElapsedTime(previous, now) < DiagnosticReportInterval)
        {
            Interlocked.Increment(ref suppressedDiagnosticCount);
            return;
        }

        var suppressed = Interlocked.Exchange(ref suppressedDiagnosticCount, 0);
        Interlocked.Exchange(ref lastDiagnosticReportedAt, now);
        var detail = suppressed > 0 ? $"（期间另有 {suppressed} 次重试信息已合并）" : string.Empty;
        DiagnosticReported?.Invoke($"{message}{detail}");
    }

    private async Task<bool> ForwardMovementAsync(
        Stream pipe,
        CancellationToken cancellationToken)
    {
        var packet = new byte[sizeof(int) * 2];
        var response = new byte[sizeof(int) + 1];
        var lastStateCheck = Stopwatch.GetTimestamp();
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(SampleInterval, cancellationToken);
            if (Volatile.Read(ref paused) != 0)
            {
                Interlocked.Exchange(ref pendingX, 0);
                Interlocked.Exchange(ref pendingY, 0);
                continue;
            }

            var deltaX = Interlocked.Exchange(ref pendingX, 0);
            var deltaY = Interlocked.Exchange(ref pendingY, 0);
            var now = Stopwatch.GetTimestamp();
            if (deltaX == 0
                && deltaY == 0
                && Stopwatch.GetElapsedTime(lastStateCheck, now) < StateInterval)
                continue;
            lastStateCheck = now;

            BinaryPrimitives.WriteInt32LittleEndian(packet, ClampToInt32(deltaX));
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(sizeof(int)), ClampToInt32(deltaY));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(PipeOperationTimeout);
            await pipe.WriteAsync(packet, timeout.Token);
            await pipe.FlushAsync(timeout.Token);
            await pipe.ReadExactlyAsync(response, timeout.Token);
            if (response[0] > 3)
                throw new InvalidDataException("子会话返回了无效的鼠标输入状态。");
            if (response[0] == 2)
            {
                var errorCode = BinaryPrimitives.ReadInt32LittleEndian(response.AsSpan(1));
                SetHandling(false);
                ReportInputFailure(errorCode);
                return false;
            }
            if (response[0] == 3)
                ReportDiagnostic("分身游戏不再是前台程序，已暂停转发鼠标移动。");

            SetHandling(response[0] == 1);
        }

        return true;
    }

    private void ReportInputFailure(int errorCode)
    {
        if (Interlocked.Exchange(ref lastReportedInputErrorCode, errorCode) == errorCode)
            return;

        var detail = errorCode == 0
            ? "Windows 未提供错误码。"
            : new Win32Exception(errorCode).Message;
        FailureReported?.Invoke($"子会话相对鼠标注入失败（Win32={errorCode}）：{detail}");
    }

    private void OnMouseMovement(int deltaX, int deltaY)
    {
        if (Volatile.Read(ref paused) != 0 || Volatile.Read(ref disposed) != 0)
            return;
        Interlocked.Add(ref pendingX, deltaX);
        Interlocked.Add(ref pendingY, deltaY);
    }

    private void SetHandling(bool value)
    {
        var next = value ? 1 : 0;
        if (Interlocked.Exchange(ref handling, next) != next)
            HandlingChanged?.Invoke(value);
    }

    private static int ClampToInt32(long value) => (int)Math.Clamp(value, int.MinValue, int.MaxValue);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        cancellation.Cancel();
        if (runTask is { } task)
            _ = task.ContinueWith(_ => cancellation.Dispose(), TaskScheduler.Default);
        else
            cancellation.Dispose();
    }
}
