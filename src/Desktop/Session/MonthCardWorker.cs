using XXB.Core.Abstractions;
using XXB.Windows.Inference;
using XXB.Windows.Input;

namespace XXB.Desktop.Session;

/// <summary>
/// 月卡跳过：独立线程，随钓鱼模块启停。
/// 05:59 开始每 100ms 搜月卡；命中或 06:03 超时后，标记跳过中（主循环停 WASD）并按两次 Esc。
/// 搜索期间不打断钓鱼的其他动作。
/// </summary>
internal sealed class MonthCardWorker : IDisposable
{
    private static readonly TimeSpan ScanInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan SearchWindow = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan SearchTimeout = TimeSpan.FromMinutes(4);
    private static readonly TimeSpan ForegroundWait = TimeSpan.FromSeconds(10);
    private const int EscapeScanCode = 0x01;

    private readonly Func<CapturedFrame?> frameProvider;
    private readonly Func<FishingVision?> visionProvider;
    private readonly Func<bool> safeMode;
    private readonly Action<string> log;
    private readonly CancellationToken cancellationToken;
    private readonly Thread thread;
    private bool skipActive;
    private bool disposed;

    public MonthCardWorker(Func<CapturedFrame?> frameProvider, Func<FishingVision?> visionProvider,
        Func<bool> safeMode, Action<string> log, CancellationToken cancellationToken)
    {
        this.frameProvider = frameProvider;
        this.visionProvider = visionProvider;
        this.safeMode = safeMode;
        this.log = log;
        this.cancellationToken = cancellationToken;
        thread = new Thread(Run) { IsBackground = true, Name = "XXB month card" };
        thread.Start();
    }

    /// <summary>跳过动作进行中：主循环应停 WASD，其他动作照常。</summary>
    public bool SkipActive => Volatile.Read(ref skipActive);

    private void Run()
    {
        var nextAt = NextScanAt(DateTime.Now);
        var searching = false;
        var timeoutAt = DateTime.MinValue;
        while (!cancellationToken.IsCancellationRequested && !Volatile.Read(ref disposed))
        {
            try
            {
                var now = DateTime.Now;
                if (!searching)
                {
                    if (now >= nextAt && now < nextAt + SearchWindow)
                    {
                        searching = true;
                        timeoutAt = nextAt + SearchTimeout;
                        log($"月卡跳过：{now:HH:mm:ss} 开始搜索");
                    }
                    else
                    {
                        Wait(500);
                        continue;
                    }
                }

                if (safeMode())
                {
                    Wait(500);
                    continue;
                }

                if (now >= timeoutAt)
                {
                    log($"月卡跳过：{now:HH:mm:ss} 搜索超时，执行跳过");
                    ExecuteSkip();
                    searching = false;
                    nextAt = NextScanAt(DateTime.Now.Add(SearchWindow));
                    continue;
                }

                if (frameProvider() is { } frame && visionProvider() is { } vision &&
                    vision.DetectMonthCard(frame))
                {
                    log($"月卡跳过：{now:HH:mm:ss} 检测到月卡，执行跳过");
                    ExecuteSkip();
                    searching = false;
                    nextAt = NextScanAt(DateTime.Now.Add(SearchWindow));
                    continue;
                }

                Wait((int)ScanInterval.TotalMilliseconds);
            }
            catch (Exception error)
            {
                log($"月卡跳过失败：{error.GetBaseException().Message}");
                Wait(1000);
            }
        }
    }

    private void ExecuteSkip()
    {
        Volatile.Write(ref skipActive, true);
        try
        {
            // 给主循环一拍时间松掉 WASD，再发 Esc。
            Wait(80);
            var deadline = DateTime.Now + ForegroundWait;
            var warned = false;
            while (!cancellationToken.IsCancellationRequested && DateTime.Now < deadline)
            {
                if (frameProvider() is { } frame && FishingInput.IsForeground(frame))
                    break;
                if (!warned && frameProvider() is not null)
                {
                    warned = true;
                    log("月卡已出现，等待游戏回到前台");
                }
                Wait(500);
            }

            if (cancellationToken.IsCancellationRequested)
                return;

            SendEscape();
            Wait(1500);
            if (!cancellationToken.IsCancellationRequested)
                SendEscape();
        }
        finally
        {
            Volatile.Write(ref skipActive, false);
        }
    }

    private void SendEscape()
    {
        FishingInput.SendKey(EscapeScanCode, up: false);
        try { Wait(30); }
        finally { FishingInput.SendKey(EscapeScanCode, up: true); }
    }

    private void Wait(int milliseconds) => cancellationToken.WaitHandle.WaitOne(milliseconds);

    private static DateTime NextScanAt(DateTime now)
    {
        var today = now.Date.AddHours(5).AddMinutes(59);
        return now < today + SearchWindow ? today : today.AddDays(1);
    }

    public void Dispose()
    {
        Volatile.Write(ref disposed, true);
        if (!thread.Join(TimeSpan.FromSeconds(2)))
        {
            // 线程卡在 Esc 等待时也要尽量松键，避免残留。
            FishingInput.SendKey(EscapeScanCode, up: true);
        }
    }
}
