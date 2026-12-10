using System.Diagnostics;
using System.Runtime.InteropServices;
using XXB.Core.Abstractions;
using XXB.Core.Woodcutting;
using XXB.Windows.Capture;

namespace XXB.Windows.Input;

public sealed class WoodInput(WindowIdentity target, Func<bool> isPaused, Action togglePause,
    Action stop, Action<string?> setWaiting) : IWoodInput
{
    private const int PauseKey = 0x78;
    private const int StopKey = 0x79;
    private const int EscapeKey = 0x1B;
    private const ushort PickupScanCode = 0x21;
    private nint window;
    private uint processId;
    private long? lastSearch;
    private bool pauseDown = IsDown(PauseKey);
    private bool stopDown = IsDown(StopKey);
    private bool escapeDown = IsDown(EscapeKey);
    private string? waiting;

    public Task HoldAsync(WoodDirection direction, int milliseconds, CancellationToken cancellationToken) =>
        ActiveTimeAsync(milliseconds, direction switch
        {
            WoodDirection.Forward => 0x11,
            WoodDirection.Left => 0x1E,
            WoodDirection.Right => 0x20,
            _ => throw new ArgumentOutOfRangeException(nameof(direction))
        }, cancellationToken);

    public Task HoldPickupAsync(int milliseconds, CancellationToken cancellationToken) =>
        ActiveTimeAsync(milliseconds, PickupScanCode, cancellationToken);

    public Task DelayAsync(int milliseconds, CancellationToken cancellationToken) =>
        ActiveTimeAsync(milliseconds, null, cancellationToken);

    public async Task ClickAsync(CancellationToken cancellationToken)
    {
        await WaitReadyAsync(cancellationToken);
        Verify(FishingInput.SendMouse(2));
        try
        {
            var start = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < 35 && Ready(cancellationToken))
                await Task.Delay(5, cancellationToken);
        }
        finally
        {
            Verify(FishingInput.SendMouse(4));
        }
    }

    private async Task ActiveTimeAsync(int milliseconds, ushort? scan, CancellationToken cancellationToken)
    {
        var elapsed = new Stopwatch();
        while (elapsed.ElapsedMilliseconds < milliseconds)
        {
            await WaitReadyAsync(cancellationToken);
            if (scan is { } down)
                Verify(FishingInput.SendKey(down, up: false));

            elapsed.Start();
            try
            {
                while (Ready(cancellationToken))
                {
                    var remaining = milliseconds - elapsed.ElapsedMilliseconds;
                    if (remaining <= 0)
                        break;
                    await Task.Delay((int)Math.Min(12, remaining), cancellationToken);
                }
            }
            finally
            {
                elapsed.Stop();
                if (scan is { } up)
                    Verify(FishingInput.SendKey(up, up: true));
            }
        }
    }

    private async Task WaitReadyAsync(CancellationToken cancellationToken)
    {
        while (!Ready(cancellationToken))
        {
            SetWaiting(isPaused() ? "已暂停" : window == 0 ? "等待目标窗口" : "等待目标窗口回到前台");
            await Task.Delay(40, cancellationToken);
        }
        SetWaiting(null);
    }

    private bool Ready(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsTarget())
        {
            window = 0;
            if (lastSearch is null || Stopwatch.GetElapsedTime(lastSearch.Value).TotalMilliseconds >= 500)
            {
                lastSearch = Stopwatch.GetTimestamp();
                window = WindowFinder.Resolve(target);
                WindowFinder.GetProcessId(window, out processId);
            }
        }

        var foreground = IsTarget() && GetForegroundWindow() == window;
        var pause = IsDown(PauseKey);
        var end = IsDown(StopKey);
        var escape = IsDown(EscapeKey);
        if (end && !stopDown || foreground && escape && !escapeDown)
            stop();
        else if (pause && !pauseDown)
            togglePause();
        pauseDown = pause;
        stopDown = end;
        escapeDown = escape;
        cancellationToken.ThrowIfCancellationRequested();
        return foreground && !isPaused();
    }

    private bool IsTarget()
    {
        if (!WindowFinder.IsVisibleWindow(window))
            return false;
        WindowFinder.GetProcessId(window, out var actual);
        return actual != 0 && actual == processId;
    }

    private void SetWaiting(string? value)
    {
        if (waiting == value)
            return;
        waiting = value;
        setWaiting(value);
    }

    private static void Verify(bool sent)
    {
        if (!sent)
            throw new InvalidOperationException("游戏输入发送失败，请检查运行权限。");
    }

    private static bool IsDown(int key) => GetAsyncKeyState(key) < 0;

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
}
