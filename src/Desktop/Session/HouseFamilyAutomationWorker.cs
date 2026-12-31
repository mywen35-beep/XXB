using System.Diagnostics;
using System.IO;
using OpenCvSharp;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;
using XXB.Windows.Inference;
using XXB.Windows.Input;

namespace XXB.Desktop.Session;

internal static class HouseFamilyAutomationCatalog
{
    public const string PierDestination = "码头";

    private static readonly string[] names =
    [
        "热贝尔", "萨飞里", "缇卡", "伊佐奇", "云果",
        "多杰郎", "哈佩诺", "鹤玉", "蛮蛮", "绵朵莉"
    ];
    private static readonly string[] transferTargetNames = [.. names, PierDestination];

    public static IReadOnlyList<string> FamilyNames { get; } = Array.AsReadOnly(names);
    public static IReadOnlyList<string> TransferTargetNames { get; } = Array.AsReadOnly(transferTargetNames);
    public const string DefaultFamily = "热贝尔";

    public static bool IsKnownTarget(string? target) =>
        target is not null && transferTargetNames.Contains(target, StringComparer.Ordinal);

    public static string NormalizeTarget(string? target) =>
        IsKnownTarget(target) ? target! : DefaultFamily;

    public static string AssetPath(string fileName) =>
        Path.Combine(AppContext.BaseDirectory, "assets", "house-family", fileName);

    public static string FamilyAssetPath(string family) => AssetPath($"{family}.png");
}

internal sealed class HouseFamilyAutomationWorker : IDisposable
{
    private const ushort ScanEscape = 0x01;
    private const ushort ScanS = 0x1F;
    private const ushort ScanF = 0x21;
    private const int PierExitMaximumMisses = 5;
    private const int PierScrollNotchCount = 5;
    private const int PierRescueFallbackClickCount = 3;
    private const double PierScrollReferenceX = 450;
    private const double PierScrollReferenceY = 680;
    private static readonly TimeSpan FramePollInterval = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LocationResetTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan ResetFrameStableTime = TimeSpan.FromMilliseconds(120);
    private static readonly TimeSpan PierExitSearchTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan EscapeRetryInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan TapDuration = TimeSpan.FromMilliseconds(35);
    private static readonly TimeSpan FamilySelectionDelay = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan PierExitConfirmDelay = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan PierAfterExitClickDelay = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan PierDialogRetryInterval = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan BetweenCoordinateClicksDelay = TimeSpan.FromMilliseconds(600);
    private static readonly WindowRegion HouseDecorationRegion = WindowRegion.FromEdges(187, 261, 726, 869);
    private static readonly WindowRegion FamilyRegion = WindowRegion.FromEdges(0, 0, 223, 1077);
    private static readonly WindowRegion FRegion = WindowRegion.FromEdges(1222, 566, 1349, 750);
    private static readonly WindowRegion PierDialogRegion = WindowRegion.FromEdges(1300, 500, 1500, 600);

    private readonly Func<CapturedFrame?> latestFrame;
    private readonly Func<bool> isSafeMode;
    private readonly Action<string> reportStatus;
    private readonly Func<CapturedFrame, bool> isForeground;
    private readonly Func<CapturedFrame, double, double, bool> clickPoint;
    private readonly Func<ushort, bool, bool> sendKey;
    private readonly CancellationTokenSource shutdown = new();
    private readonly object inputGate = new();
    private readonly HashSet<ushort> heldKeys = [];
    private string? lastReportedStatus;
    private int started;
    private int stopped;

    public HouseFamilyAutomationWorker(
        Func<CapturedFrame?> latestFrame,
        Func<bool> isSafeMode,
        Action<string> reportStatus,
        Func<CapturedFrame, bool>? isForeground = null,
        Func<CapturedFrame, double, double, bool>? clickPoint = null,
        Func<ushort, bool, bool>? sendKey = null)
    {
        this.latestFrame = latestFrame ?? throw new ArgumentNullException(nameof(latestFrame));
        this.isSafeMode = isSafeMode ?? throw new ArgumentNullException(nameof(isSafeMode));
        this.reportStatus = reportStatus ?? throw new ArgumentNullException(nameof(reportStatus));
        this.isForeground = isForeground ?? FishingInput.IsForeground;
        this.clickPoint = clickPoint ?? ((frame, x, y) =>
            new FishingInput().ClickReferencePoint(frame, x, y, safeMode: false));
        this.sendKey = sendKey ?? FishingInput.SendKey;
    }

    public bool IsCancellationRequested => shutdown.IsCancellationRequested;

    public void Stop()
    {
        if (Interlocked.Exchange(ref stopped, 1) != 0)
            return;

        shutdown.Cancel();
        ReleaseHeldKeys();
    }

    public Task RunAsync(string family, long afterSequence)
    {
        if (!HouseFamilyAutomationCatalog.IsKnownTarget(family))
            throw new InvalidDataException("请选择有效的传送目标。");
        return RunTransferAsync(family, afterSequence, shutdown.Token);
    }

    internal async Task RunLocationResetAsync(long afterSequence, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token, ct);
        stop.CancelAfter(LocationResetTimeout);
        try
        {
            await RunTransferAsync(null, afterSequence, stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !shutdown.IsCancellationRequested)
        {
            throw new TimeoutException("家装传送重置位置超时，已停止。");
        }
    }

    private async Task RunTransferAsync(string? family, long afterSequence, CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref started, 1) != 0)
            throw new InvalidOperationException("家庭自动化任务已启动。");
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            Report("正在准备识别图片");
            var isLocationReset = family is null;
            var housePath = HouseFamilyAutomationCatalog.AssetPath("家装.png");
            var promptPath = HouseFamilyAutomationCatalog.AssetPath("F.png");
            using var houseSearch = isLocationReset ? null : new FishingImageSearch(
                File.ReadAllBytes(housePath), new ImageSearchOptions());

            if (family == HouseFamilyAutomationCatalog.PierDestination)
            {
                using var exitSearch = new FishingImageSearch(
                    File.ReadAllBytes(HouseFamilyAutomationCatalog.AssetPath("脱离.png")),
                    new ImageSearchOptions());
                using var rescueSearch = new FishingImageSearch(
                    File.ReadAllBytes(HouseFamilyAutomationCatalog.AssetPath("救援.png")),
                    new ImageSearchOptions());
                using var entranceSearch = new FishingImageSearch(
                    File.ReadAllBytes(HouseFamilyAutomationCatalog.AssetPath("入口.png")),
                    new ImageSearchOptions());

                if (await RunPierAutomationAsync(
                        houseSearch!, exitSearch, rescueSearch, entranceSearch, afterSequence, cancellationToken)
                    .ConfigureAwait(false))
                    Report("已完成");
                return;
            }

            using var familySearch = family is null ? null : new FishingImageSearch(
                File.ReadAllBytes(HouseFamilyAutomationCatalog.FamilyAssetPath(family)), new ImageSearchOptions());
            using var fSearch = isLocationReset ? null : new FishingImageSearch(
                File.ReadAllBytes(promptPath), new ImageSearchOptions());
            using var resetHouse = isLocationReset ? FriendlyDailyImageSearch.BuiltIn(housePath, 80) : null;
            using var resetPrompt = isLocationReset ? FriendlyDailyImageSearch.BuiltIn(promptPath, 80) : null;

            Report("正在搜索家装");
            var (houseFrame, houseHit) = await FindMatchAsync(
                resetHouse is not null ? resetHouse.Find : houseSearch!.Find,
                HouseDecorationRegion, "正在搜索家装", afterSequence,
                sendEscapeOnMiss: true, holdS: false, cancellationToken).ConfigureAwait(false);
            var clickedHouse = await ClickMatchAsync(
                houseFrame, houseHit, "等待目标窗口前台", cancellationToken).ConfigureAwait(false);

            var clickedSelection = clickedHouse;
            if (familySearch is not null)
            {
                Report($"正在搜索{family}");
                var familyFrame = await WaitForNextFrameAsync(clickedHouse.Sequence, cancellationToken).ConfigureAwait(false);
                var (matchedFamilyFrame, familyHit) = await FindMatchAsync(
                    familySearch.Find, FamilyRegion, $"正在搜索{family}", familyFrame.Sequence,
                    sendEscapeOnMiss: false, holdS: false, cancellationToken).ConfigureAwait(false);
                clickedSelection = await ClickMatchAsync(
                    matchedFamilyFrame, familyHit, "等待目标窗口前台", cancellationToken).ConfigureAwait(false);
            }

            var clickedFirstPoint = await ClickTransferPointAsync(clickedSelection, 1740, 1000,
                FamilySelectionDelay, "第一个", isLocationReset, cancellationToken).ConfigureAwait(false);
            var clickedSecondPoint = await ClickTransferPointAsync(clickedFirstPoint, 1152, 680,
                BetweenCoordinateClicksDelay, "第二个", isLocationReset, cancellationToken).ConfigureAwait(false);

            Report("按住 S 搜索 F");
            var fStartFrame = await WaitForNextFrameAsync(clickedSecondPoint.Sequence, cancellationToken)
                .ConfigureAwait(false);
            var (fFrame, _) = await FindMatchAsync(
                resetPrompt is not null ? resetPrompt.Find : fSearch!.Find,
                FRegion, "按住 S 搜索 F", fStartFrame.Sequence,
                sendEscapeOnMiss: false, holdS: true, cancellationToken).ConfigureAwait(false);

            ReleaseKey(ScanS);
            await TapKeyAsync(fFrame, ScanF, cancellationToken).ConfigureAwait(false);
            if (!isLocationReset)
                Report("已完成");
        }
        finally
        {
            ReleaseHeldKeys();
        }
    }

    private async Task<CapturedFrame> ClickTransferPointAsync(CapturedFrame previousClickFrame, int x, int y,
        TimeSpan settle, string ordinal, bool confirmTransition, CancellationToken ct)
    {
        if (confirmTransition)
            return await ClickResetPointAsync(previousClickFrame, x, y, settle, ct).ConfigureAwait(false);

        Report($"正在点击{ordinal}坐标");
        await Task.Delay(settle, ct).ConfigureAwait(false);
        var frame = await WaitForNextFrameAsync(previousClickFrame.Sequence, ct).ConfigureAwait(false);
        return await ClickPointAsync(frame, x, y, "等待目标窗口前台", ct).ConfigureAwait(false);
    }

    private async Task<CapturedFrame> ClickResetPointAsync(CapturedFrame previousClickFrame, int x, int y,
        TimeSpan settle, CancellationToken ct)
    {
        var point = $"({x},{y})";
        var readyAt = Stopwatch.GetTimestamp() + (long)(settle.TotalSeconds * Stopwatch.Frequency);
        var region = WindowRegion.FromEdges(x - 64, y - 40, x + 64, y + 40);
        using var baseline = new Mat();
        using var current = new Mat();
        using var stable = new Mat();
        using var difference = new Mat();
        if (!ReadResetClickArea(previousClickFrame, region, baseline))
            throw new InvalidOperationException($"无法读取家装坐标 {point} 的点击前画面。");

        Report($"正在等待家装坐标 {point} 附近的画面变化并稳定");
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(SearchTimeout);
        var token = wait.Token;
        var sequence = previousClickFrame.Sequence;
        var contentTime = previousClickFrame.CapturedContentTimestamp;
        long? stableSince = null;
        var confirmed = false;
        try
        {
            while (true)
            {
                await Task.Delay(FramePollInterval, token).ConfigureAwait(false);
                var frame = await WaitForNextFrameAsync(sequence, token).ConfigureAwait(false);
                sequence = frame.Sequence;
                EnsureNotInSafeMode(token);
                if (frame.CapturedContentTimestamp <= contentTime)
                    continue;
                contentTime = frame.CapturedContentTimestamp;

                if (!isForeground(frame) || contentTime < readyAt ||
                    !ReadResetClickArea(frame, region, current) || !IsVisibleChange())
                {
                    stableSince = null;
                    continue;
                }

                if (stableSince is null || ChangedFraction(stable) > .06)
                {
                    current.CopyTo(stable);
                    stableSince = contentTime;
                    continue;
                }
                if (Stopwatch.GetElapsedTime(stableSince.Value, contentTime) < ResetFrameStableTime)
                    continue;

                confirmed = true;
                token.ThrowIfCancellationRequested();
                if (clickPoint(frame, x, y))
                {
                    Report($"家装坐标 {point}：画面已变化并稳定，已发送点击");
                    return frame;
                }
                stableSince = null;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            var reason = confirmed ? "已检测到画面变化，但未能发送点击" : "未检测到画面变化并稳定";
            throw new TimeoutException($"家装坐标 {point}：{reason}，已停止位置重置。");
        }

        bool IsVisibleChange()
        {
            Cv2.MeanStdDev(current, out var mean, out var contrast);
            return mean.Val0 >= 24 && contrast.Val0 >= 8 && ChangedFraction(baseline) >= .15;
        }

        double ChangedFraction(Mat reference)
        {
            Cv2.Absdiff(reference, current, difference);
            Cv2.Threshold(difference, difference, 18, 255, ThresholdTypes.Binary);
            return Cv2.CountNonZero(difference) / (double)difference.Total();
        }
    }

    private static bool ReadResetClickArea(CapturedFrame frame, WindowRegion region, Mat destination)
    {
        if (!CaptureCoordinateMapper.TryMapReferenceRegionToFrame(frame, region, frame.Width, frame.Height, out var bounds))
            return false;

        using var image = FishingVision.NativeImage(frame);
        using var area = new Mat(image, new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height));
        using var sample = new Mat();
        // Sample the button neighborhood rather than the moving world or the family list.
        Cv2.Resize(area, sample, new Size(48, 30), interpolation: InterpolationFlags.Area);
        Cv2.CvtColor(sample, destination, ColorConversionCodes.BGRA2GRAY);
        return true;
    }

    private async Task<bool> RunPierAutomationAsync(
        FishingImageSearch houseSearch,
        FishingImageSearch exitSearch,
        FishingImageSearch rescueSearch,
        FishingImageSearch entranceSearch,
        long afterSequence,
        CancellationToken cancellationToken)
    {
        var exitMissCount = 0;

        bool RegisterExitMiss()
        {
            exitMissCount++;
            if (exitMissCount >= PierExitMaximumMisses)
            {
                Report("脱离连续 5 次未找到，已结束本次传送");
                return false;
            }

            Report($"第 {exitMissCount} 次未找到脱离，返回家装步骤");
            return true;
        }

        while (true)
        {
            Report("正在搜索家装");
            var (houseFrame, _) = await FindMatchAsync(
                houseSearch.Find, HouseDecorationRegion, "正在搜索家装", afterSequence,
                sendEscapeOnMiss: true, holdS: false, cancellationToken).ConfigureAwait(false);
            var scrolledHouse = await ScrollDownAtReferencePointAsync(
                houseFrame, PierScrollReferenceX, PierScrollReferenceY,
                "等待目标窗口前台", cancellationToken).ConfigureAwait(false);

            CapturedFrame exitFrame;
            ImageSearchHit exitHit;
            try
            {
                Report("正在搜索脱离");
                (exitFrame, exitHit) = await FindMatchAsync(
                    exitSearch.Find, WindowRegion.Full, "正在搜索脱离", scrolledHouse.Sequence,
                    sendEscapeOnMiss: false, holdS: false, cancellationToken,
                    timeout: PierExitSearchTimeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                if (!RegisterExitMiss())
                    return false;
                afterSequence = latestFrame()?.Sequence ?? scrolledHouse.Sequence;
                continue;
            }

            await Task.Delay(PierExitConfirmDelay, cancellationToken).ConfigureAwait(false);
            try
            {
                Report("正在重新确认脱离");
                (exitFrame, exitHit) = await FindMatchAsync(
                    exitSearch.Find, WindowRegion.Full, "正在重新确认脱离", exitFrame.Sequence,
                    sendEscapeOnMiss: false, holdS: false, cancellationToken,
                    timeout: PierExitSearchTimeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                if (!RegisterExitMiss())
                    return false;
                afterSequence = latestFrame()?.Sequence ?? exitFrame.Sequence;
                continue;
            }

            var clickedExit = await ClickMatchAsync(
                exitFrame, exitHit, "等待目标窗口前台", cancellationToken).ConfigureAwait(false);

            await Task.Delay(PierAfterExitClickDelay, cancellationToken).ConfigureAwait(false);

            Report("正在搜索救援");
            var (rescueFrame, rescueHit) = await FindMatchAsync(
                rescueSearch.Find, PierDialogRegion, "正在搜索救援", clickedExit.Sequence,
                sendEscapeOnMiss: false, holdS: false, cancellationToken,
                onMissAsync: async (frame, searchToken) =>
                {
                    for (var click = 0; click < PierRescueFallbackClickCount; click++)
                    {
                        frame = await ClickPointAsync(
                            frame, 1376, 564, "等待目标窗口前台", searchToken).ConfigureAwait(false);
                    }
                    await Task.Delay(PierDialogRetryInterval, searchToken).ConfigureAwait(false);
                }).ConfigureAwait(false);

            if (!CaptureCoordinateMapper.TryMapFramePointToReference(
                    rescueFrame, rescueHit.X + rescueHit.Width / 2d,
                    rescueHit.Y + rescueHit.Height / 2d, out var rescueX, out var rescueY))
                throw new InvalidOperationException("无法将救援匹配位置映射到目标窗口坐标。");

            var firstRescueClick = await ClickPointAsync(
                rescueFrame, rescueX, rescueY, "等待目标窗口前台", cancellationToken).ConfigureAwait(false);
            var secondRescueClick = await ClickPointAsync(
                firstRescueClick, rescueX, rescueY, "等待目标窗口前台", cancellationToken).ConfigureAwait(false);

            Report("正在搜索入口");
            var (entranceFrame, entranceHit) = await FindMatchAsync(
                entranceSearch.Find, PierDialogRegion, "正在搜索入口", secondRescueClick.Sequence,
                sendEscapeOnMiss: false, holdS: false, cancellationToken,
                onMissAsync: async (frame, searchToken) =>
                {
                    await ClickPointAsync(
                        frame, 380, 750, "等待目标窗口前台", searchToken).ConfigureAwait(false);
                    await Task.Delay(PierDialogRetryInterval, searchToken).ConfigureAwait(false);
                }).ConfigureAwait(false);

            if (!CaptureCoordinateMapper.TryMapFramePointToReference(
                    entranceFrame, entranceHit.X + entranceHit.Width / 2d,
                    entranceHit.Y + entranceHit.Height / 2d, out var entranceX, out var entranceY))
                throw new InvalidOperationException("无法将入口匹配位置映射到目标窗口坐标。");

            var clickedEntrance = await ClickPointAsync(
                entranceFrame, entranceX, entranceY, "等待目标窗口前台", cancellationToken)
                .ConfigureAwait(false);
            await ClickPointAsync(
                clickedEntrance, entranceX, entranceY, "等待目标窗口前台", cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
    }

    private async Task<(CapturedFrame Frame, ImageSearchHit Hit)> FindMatchAsync(
        Func<Mat, WindowRegion, CapturedFrame, CancellationToken, ImageSearchHit?> find,
        WindowRegion region,
        string stage,
        long afterSequence,
        bool sendEscapeOnMiss,
        bool holdS,
        CancellationToken cancellationToken,
        Func<CapturedFrame, CancellationToken, Task>? onMissAsync = null,
        TimeSpan? timeout = null)
    {
        var searchDuration = timeout ?? SearchTimeout;
        using var searchTimeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        searchTimeoutSource.CancelAfter(searchDuration);
        var searchToken = searchTimeoutSource.Token;
        var startedAt = Stopwatch.GetTimestamp();

        void ThrowIfSearchTimedOut()
        {
            if (Stopwatch.GetElapsedTime(startedAt) >= searchDuration)
                searchTimeoutSource.Cancel();
            searchToken.ThrowIfCancellationRequested();
        }

        try
        {
            while (true)
            {
                var frame = await WaitForNextFrameAsync(afterSequence, searchToken).ConfigureAwait(false);
                ThrowIfSearchTimedOut();
                afterSequence = frame.Sequence;
                EnsureNotInSafeMode(searchToken);

                if (!isForeground(frame))
                {
                    if (holdS)
                        ReleaseKey(ScanS);
                    Report("等待目标窗口前台");
                    continue;
                }

                Report(stage);
                if (holdS)
                    HoldS(frame, searchToken);

                using var image = FishingVision.NativeImage(frame);
                ThrowIfSearchTimedOut();
                var hit = find(image, region, frame, searchToken);
                ThrowIfSearchTimedOut();
                if (hit is { } match)
                    return (frame, match);

                if (sendEscapeOnMiss)
                {
                    Report("未找到家装，正在按 Esc 重试");
                    await TapKeyAsync(frame, ScanEscape, searchToken).ConfigureAwait(false);
                    await Task.Delay(EscapeRetryInterval, searchToken).ConfigureAwait(false);
                }
                else if (onMissAsync is not null)
                {
                    await onMissAsync(frame, searchToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (
            searchTimeoutSource.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"{stage}超过 {searchDuration.TotalSeconds:0.###} 秒，已结束本次自动化。");
        }
    }

    private async Task<CapturedFrame> ScrollDownAtReferencePointAsync(
        CapturedFrame frame,
        double referenceX,
        double referenceY,
        string waitingStatus,
        CancellationToken cancellationToken)
    {
        var input = new FishingInput();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureNotInSafeMode(cancellationToken);
            if (input.ScrollWheelDownReferencePoint(
                    frame, referenceX, referenceY, PierScrollNotchCount, safeMode: false))
                return frame;

            Report(waitingStatus);
            frame = await WaitForNextFrameAsync(frame.Sequence, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<CapturedFrame> ClickMatchAsync(
        CapturedFrame frame,
        ImageSearchHit hit,
        string waitingStatus,
        CancellationToken cancellationToken)
    {
        if (!CaptureCoordinateMapper.TryMapFramePointToReference(
                frame, hit.X + hit.Width / 2d, hit.Y + hit.Height / 2d,
                out var referenceX, out var referenceY))
            throw new InvalidOperationException("无法将匹配位置映射到目标窗口坐标。");

        return await ClickPointAsync(frame, referenceX, referenceY, waitingStatus, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<CapturedFrame> ClickPointAsync(
        CapturedFrame frame,
        double x,
        double y,
        string waitingStatus,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureNotInSafeMode(cancellationToken);
            if (isForeground(frame) && clickPoint(frame, x, y))
                return frame;

            ReleaseKey(ScanS);
            Report(waitingStatus);
            frame = await WaitForNextFrameAsync(frame.Sequence, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<CapturedFrame> WaitForNextFrameAsync(
        long afterSequence,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (latestFrame() is { } frame && frame.Sequence != afterSequence)
                return frame;
            await Task.Delay(FramePollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task TapKeyAsync(
        CapturedFrame frame,
        ushort scanCode,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureNotInSafeMode(cancellationToken);
        if (!isForeground(frame))
            throw new InvalidOperationException("目标窗口已失去前台，无法发送按键。");

        lock (inputGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!sendKey(scanCode, false))
                throw new IOException("按键按下失败。");
            heldKeys.Add(scanCode);
        }

        try
        {
            await Task.Delay(TapDuration, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReleaseKey(scanCode);
        }
    }

    private void HoldS(CapturedFrame frame, CancellationToken cancellationToken)
    {
        EnsureNotInSafeMode(cancellationToken);
        if (!isForeground(frame))
            return;

        lock (inputGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (heldKeys.Contains(ScanS))
                return;
            if (!sendKey(ScanS, false))
                throw new IOException("S 键按下失败。");
            heldKeys.Add(ScanS);
        }
    }

    private void ReleaseKey(ushort scanCode)
    {
        lock (inputGate)
        {
            if (!heldKeys.Contains(scanCode))
                return;
            if (!sendKey(scanCode, true))
            {
                Report("按键释放失败，请检查目标窗口状态");
                return;
            }
            heldKeys.Remove(scanCode);
        }
    }

    private void ReleaseHeldKeys()
    {
        lock (inputGate)
        {
            foreach (var scanCode in heldKeys.ToArray())
                if (sendKey(scanCode, true))
                    heldKeys.Remove(scanCode);
        }
    }

    private void EnsureNotInSafeMode(CancellationToken cancellationToken)
    {
        if (isSafeMode())
        {
            Stop();
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("安全模式已开启。");
        }
    }

    private void Report(string status)
    {
        var previous = Interlocked.Exchange(ref lastReportedStatus, status);
        if (!string.Equals(previous, status, StringComparison.Ordinal))
            reportStatus(status);
    }

    public void Dispose()
    {
        Stop();
        shutdown.Dispose();
    }
}
