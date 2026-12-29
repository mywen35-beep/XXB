using XXB.Core.Abstractions;
using XXB.Windows.Inference;
using XXB.Windows.Input;
using XXB.Windows.Ocr;

namespace XXB.Desktop.Session;

/// <summary>
/// 月/季卡跳过的每日调度与检测。
/// 到时由钓鱼主循环暂停所有输入后调用搜索；命中或超时后按 Esc 并点击。
/// </summary>
internal sealed class MonthCardWorker : IDisposable
{
    private sealed class SkipExecutionException(string message) : InvalidOperationException(message) { }

    private static readonly TimeSpan ScanInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan OcrScanInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan SearchTimeout = TimeSpan.FromMinutes(4);
    private static readonly TimeSpan ForegroundWait = TimeSpan.FromSeconds(10);
    private const int MaximumToolTabRecoveryEscapes = 5;
    private const int OcrDetectionDimension = 960;
    private const int EscapeScanCode = 0x01;

    internal readonly record struct ToolTabRecoveryResult(bool Completed, bool TabFound, int EscapeCount);

    private readonly Func<CapturedFrame?> frameProvider;
    private readonly Func<FishingVision?> visionProvider;
    private readonly Func<bool> safeMode;
    private readonly InputActionGate? inputGate;
    private readonly FishingInput input = new();
    private readonly Action<string> log;
    private readonly string ocrModelDirectory;
    private readonly CancellationToken cancellationToken;
    private DateTime nextScanAt;
    private bool disposed;

    public MonthCardWorker(Func<CapturedFrame?> frameProvider, Func<FishingVision?> visionProvider,
        Func<bool> safeMode, Action<string> log, string ocrModelDirectory, CancellationToken cancellationToken,
        InputActionGate? inputGate = null)
    {
        this.frameProvider = frameProvider;
        this.visionProvider = visionProvider;
        this.safeMode = safeMode;
        this.inputGate = inputGate;
        this.log = log;
        this.ocrModelDirectory = ocrModelDirectory;
        this.cancellationToken = cancellationToken;
        nextScanAt = NextScanAt(DateTime.Now);
    }

    internal bool IsDue(DateTime localNow) => localNow >= nextScanAt;

    internal void CompleteScheduledRun(DateTime localNow) => nextScanAt = NextScanAt(localNow);

    /// <summary>由钓鱼主循环在关闭共享输入门闩后调用。</summary>
    internal void RunScheduledSearch()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var timeoutAt = DateTime.Now + SearchTimeout;
        using var ocrScanner = new OcrScanner(frameProvider, safeMode, ocrModelDirectory, log);
        log($"月/季卡跳过：{DateTime.Now:HH:mm:ss} 开始搜索");

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(disposed, this);

            try
            {
                var now = DateTime.Now;
                if (safeMode())
                {
                    Wait(500);
                    continue;
                }

                if (now >= timeoutAt)
                {
                    log($"月/季卡跳过：{now:HH:mm:ss} 搜索超时，执行跳过");
                    CompleteSkipOrThrow();
                    return;
                }

                if (frameProvider() is { } frame &&
                    visionProvider() is { } vision && vision.DetectMonthCard(frame))
                {
                    log($"月/季卡跳过：{now:HH:mm:ss} 检测到卡片或奖励提示，执行跳过");
                    CompleteSkipOrThrow();
                    return;
                }

                var matchedCharacter = ocrScanner.TakeMatch();
                if (matchedCharacter != default)
                {
                    log($"月/季卡跳过：{now:HH:mm:ss} 全屏 OCR 识别到“{matchedCharacter}”，执行跳过");
                    CompleteSkipOrThrow();
                    return;
                }

                Wait((int)ScanInterval.TotalMilliseconds);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error) when (error is not SkipExecutionException)
            {
                log($"月/季卡跳过失败：{error.GetBaseException().Message}");
                Wait(1000);
            }
        }
    }

    private void CompleteSkipOrThrow()
    {
        if (ExecuteSkip())
            return;

        cancellationToken.ThrowIfCancellationRequested();
        throw new SkipExecutionException("月/季卡跳过输入失败，钓鱼保持暂停。");
    }

    private sealed class OcrScanner : IDisposable
    {
        private readonly Func<CapturedFrame?> frameProvider;
        private readonly Func<bool> safeMode;
        private readonly string modelDirectory;
        private readonly Action<string> log;
        private readonly Thread thread;
        private int stopped;
        private int matchedCharacter;

        public OcrScanner(Func<CapturedFrame?> frameProvider, Func<bool> safeMode,
            string modelDirectory, Action<string> log)
        {
            this.frameProvider = frameProvider;
            this.safeMode = safeMode;
            this.modelDirectory = modelDirectory;
            this.log = log;
            thread = new Thread(Run) { IsBackground = true, Name = "XXB month card OCR" };
            thread.Start();
        }

        public char TakeMatch() => (char)Interlocked.Exchange(ref matchedCharacter, 0);

        private void Run()
        {
            PaddleTextRecognizer? recognizer = null;
            try
            {
                recognizer = new PaddleTextRecognizer(modelDirectory);
                var nextScanAt = DateTime.MinValue;
                var lastFrameSequence = long.MinValue;
                while (Volatile.Read(ref stopped) == 0)
                {
                    if (!safeMode() && DateTime.Now >= nextScanAt && frameProvider() is { } frame &&
                        frame.Sequence != lastFrameSequence)
                    {
                        lastFrameSequence = frame.Sequence;
                        var text = recognizer.Recognize(frame, WindowRegion.Full, OcrDetectionDimension);
                        nextScanAt = DateTime.Now + OcrScanInterval;
                        var matched = text.FirstOrDefault(character => character is '天' or '奇' or '宝');
                        if (matched != default)
                        {
                            Interlocked.Exchange(ref matchedCharacter, matched);
                            return;
                        }
                    }

                    Thread.Sleep(100);
                }
            }
            catch (Exception error)
            {
                log($"月/季卡跳过：全屏 OCR 失败，本轮继续使用图片搜索：{error.GetBaseException().Message}");
            }
            finally
            {
                recognizer?.Dispose();
            }
        }

        public void Dispose() => Interlocked.Exchange(ref stopped, 1);
    }

    private bool ExecuteSkip()
    {
        // 主循环已暂停输入；留一拍确认先前动作的按键都已松开。
        Wait(80);
        if (cancellationToken.IsCancellationRequested)
            return false;

        var deadline = DateTime.Now + ForegroundWait;
        var warned = false;
        var foreground = false;
        while (!cancellationToken.IsCancellationRequested && DateTime.Now < deadline)
        {
            if (frameProvider() is { } frame && FishingInput.IsForeground(frame))
            {
                foreground = true;
                break;
            }
            if (!warned && frameProvider() is not null)
            {
                warned = true;
                log("月/季卡已出现，等待游戏回到前台");
            }
            Wait(500);
        }

        if (!foreground)
            return false;
        if (!SendEscapeAndClick())
            return false;
        Wait(1500);
        if (cancellationToken.IsCancellationRequested || !SendEscapeAndClick())
            return false;

        var recovery = RecoverToolTab(
            DetectFishingToolTab,
            SendEscapeAndClick,
            () => Wait(1000));
        if (!recovery.Completed)
            return false;
        if (recovery.TabFound)
            log($"月/季卡跳过：已检测到右下角 Tab，结束跳过流程（补充 Esc {recovery.EscapeCount} 次）");
        else
            log($"月/季卡跳过：补充按 Esc {recovery.EscapeCount} 次后仍未检测到右下角 Tab，按次数上限结束跳过流程");
        return true;
    }

    internal static ToolTabRecoveryResult RecoverToolTab(
        Func<bool> detectToolTab, Func<bool> pressEscape, Action waitOneSecond)
    {
        ArgumentNullException.ThrowIfNull(detectToolTab);
        ArgumentNullException.ThrowIfNull(pressEscape);
        ArgumentNullException.ThrowIfNull(waitOneSecond);

        var escapeCount = 0;
        while (true)
        {
            if (detectToolTab())
                return new(true, true, escapeCount);
            if (escapeCount >= MaximumToolTabRecoveryEscapes)
                return new(true, false, escapeCount);
            if (!pressEscape())
                return new(false, false, escapeCount);

            escapeCount++;
            waitOneSecond();
        }
    }

    private bool DetectFishingToolTab()
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (frameProvider() is not { } frame || !FishingInput.IsForeground(frame) ||
            visionProvider() is not { } vision)
            return false;
        return vision.DetectTool(frame);
    }

    internal static bool PressEscapeAndClick(
        Func<bool> pressEscape, Action<int> wait, Func<double, double, bool> click)
    {
        if (!pressEscape())
            return false;

        wait(200);
        return click(1800, 800);
    }

    private bool SendEscapeAndClick()
    {
        bool Send()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (safeMode() || frameProvider() is not { } frame || !FishingInput.IsForeground(frame))
                return false;

            bool PressEscape()
            {
                if (!FishingInput.SendKey(EscapeScanCode, up: false))
                    return false;
                bool released;
                try
                {
                    Wait(80);
                }
                finally
                {
                    released = FishingInput.SendKey(EscapeScanCode, up: true);
                }
                return released && !cancellationToken.IsCancellationRequested;
            }

            bool Click(double x, double y)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return frameProvider() is { } current && current.Window == frame.Window &&
                    current.ProcessId == frame.ProcessId && input.ClickReferencePoint(current, x, y, safeMode());
            }

            return PressEscapeAndClick(PressEscape, Wait, Click);
        }

        if (inputGate is null)
            return Send();
        return inputGate.TryRun(Send, out var sent, allowWhenPaused: true) && sent;
    }

    private void Wait(int milliseconds) => cancellationToken.WaitHandle.WaitOne(milliseconds);

    private static DateTime NextScanAt(DateTime now)
    {
        var today = now.Date.AddHours(5).AddMinutes(59).AddSeconds(45);
        return now <= today ? today : today.AddDays(1);
    }

    public void Dispose()
    {
        disposed = true;
    }
}
