using System.Runtime.InteropServices;
using XXB.Core.Abstractions;
using XXB.Windows.Capture;

namespace XXB.Windows.Input;

internal enum GameWindowForegroundResult
{
    ForegroundOrRequested,
    TargetUnavailable,
    ActivationDenied
}

internal sealed class GameWindowForeground
{
    private const int SwRestore = 9;
    private WindowIdentity? lastTarget;
    private nint lastWindow;
    private uint lastProcessId;

    public GameWindowForegroundResult Maintain(WindowIdentity target)
    {
        if (lastTarget == target && lastWindow != 0 && GetForegroundWindow() == lastWindow &&
            WindowFinder.IsVisibleWindow(lastWindow) && !WindowFinder.IsMinimized(lastWindow))
        {
            WindowFinder.GetProcessId(lastWindow, out var processId);
            if (processId == lastProcessId)
                return GameWindowForegroundResult.ForegroundOrRequested;
        }

        lastTarget = target;
        if (!WindowGeometry.TryResolveWindow(target, out lastWindow, out lastProcessId))
            return GameWindowForegroundResult.TargetUnavailable;

        var restoring = WindowFinder.IsMinimized(lastWindow) && ShowWindowAsync(lastWindow, SwRestore);
        return GetForegroundWindow() == lastWindow || SetForegroundWindow(lastWindow) || restoring
            ? GameWindowForegroundResult.ForegroundOrRequested
            : GameWindowForegroundResult.ActivationDenied;
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint window);

    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(nint window, int command);
}
