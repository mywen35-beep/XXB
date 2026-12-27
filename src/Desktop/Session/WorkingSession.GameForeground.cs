using System.Windows.Threading;
using XXB.Core.Abstractions;
using XXB.Windows.Input;

namespace XXB.Desktop.Session;

internal sealed partial class WorkingSession
{
    private readonly DispatcherTimer gameForegroundTimer;
    private readonly Func<WindowIdentity, GameWindowForegroundResult> maintainGameForeground;
    private readonly HashSet<GameWindowForegroundResult> reportedForegroundFailures = [];

    public bool KeepGameForeground => settings.KeepGameForeground;

    public void SetKeepGameForeground(bool enabled)
    {
        if (disposed || KeepGameForeground == enabled)
            return;

        settings = settings with { KeepGameForeground = enabled };
        SyncGameForeground();
        SaveSettings();
    }

    private bool ShouldKeepGameForeground => !disposed && KeepGameForeground &&
        (running.Values.Any(run => !run.Source.IsCancellationRequested) ||
         (houseFamilyAutomationWorker is { IsCancellationRequested: false } && HouseFamilyAutomationRunning));

    private void SyncGameForeground()
    {
        if (!ShouldKeepGameForeground)
        {
            gameForegroundTimer.Stop();
            reportedForegroundFailures.Clear();
        }
        else if (!gameForegroundTimer.IsEnabled)
        {
            gameForegroundTimer.Start();
            MaintainGameForeground();
        }
    }

    private void MaintainGameForeground()
    {
        if (!ShouldKeepGameForeground)
        {
            SyncGameForeground();
            return;
        }

        var result = maintainGameForeground(TargetIdentity);
        if (result == GameWindowForegroundResult.ForegroundOrRequested || !reportedForegroundFailures.Add(result))
            return;

        Log(LogLevel.Warning, "窗口", result == GameWindowForegroundResult.TargetUnavailable
            ? "未找到目标游戏窗口，将继续尝试保持前台"
            : "Windows 未允许将目标游戏窗口切到前台，将继续尝试");
    }
}
