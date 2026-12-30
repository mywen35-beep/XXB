using System.Diagnostics;
using System.IO;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;
using XXB.Windows.Inference;
using XXB.Windows.Input;

namespace XXB.Desktop.Session;

internal sealed partial class WorkingSession
{
    private static readonly TimeSpan DefaultFishingFrameDelay = TimeSpan.FromMilliseconds(33);
    private static readonly TimeSpan TransientCaptureGracePeriod = TimeSpan.FromSeconds(1);
    private const float DragFishDetectionThreshold = .30f;
    /// <summary>
    /// 转向速度整体缩放。决定“看起来转多快”，与配置里的 TurnSpeed 相乘；
    /// 调小更稳，调大更灵敏。改这一个常量即可微调，不用动配置。
    /// </summary>
    private const double CoastTurnScale = 0.55;
    /// <summary>右下角 Tab 缺失时，两次尝试点击恢复之间的间隔（秒）。</summary>
    private const int NavigationTabRetrySeconds = 3;
    /// <summary>连续两次拖漂超限后转入寻路时，暂停找鱼的时长。</summary>
    private static readonly TimeSpan FishSearchMute = TimeSpan.FromSeconds(3);
    /// <summary>调整视角里短按 W 松开后的停顿，让视角落稳再继续微调。</summary>
    private const int ForwardSettleMilliseconds = 100;
    private const int PostBiteAdvanceMilliseconds = 200;
    /// <summary>进入寻路阶段后先等画面稳定，再开始右下角 Tab 采样，避免起步瞬间误判缺失。</summary>
    private static readonly TimeSpan NavigationTabWarmup = TimeSpan.FromMilliseconds(300);
    /// <summary>检测到体力耗尽后，等待右下角 Tab 恢复确认的最长时长。</summary>
    private static readonly TimeSpan StaminaTabConfirmationWindow = TimeSpan.FromSeconds(2);
    private readonly FishingInput input = new();
    private readonly FishingModelCache<YoloModel> fishingFishModels = new(model => model.HasLiveWorker);
    private readonly FishingModelCache<YoloModel> fishingNavigationModels = new(model => model.HasLiveWorker);
    private readonly CancellationTokenSource fishingModelShutdown = new();
    private MouseMotionController? mouseMotion;
    private KeyboardPulseController? keyboard;
    private TimeSpan lastCoastTurnAt;
    private long patrolMovementUntil;
    private bool isReeling;

    internal static int NextNewCatchClickIntervalMilliseconds() => Random.Shared.Next(200, 601);

    internal static bool IsStaminaTabConfirmationPending(
        long staminaDetectedAt, long confirmedForStaminaAt, long now) =>
        staminaDetectedAt != 0 && confirmedForStaminaAt != staminaDetectedAt &&
        Stopwatch.GetElapsedTime(staminaDetectedAt, now) < StaminaTabConfirmationWindow;

    internal static bool ShouldWaitForFishingWindow(bool safeMode, bool isForeground, bool backgroundReel) =>
        !safeMode && !isForeground && !backgroundReel;

    internal static double PatrolTurnSpeed(int turn, double mouseScale, TimeSpan? frameInterval) =>
        turn * mouseScale * CoastTurnScale / (frameInterval is { } interval
            ? Math.Max(0.016, interval.TotalSeconds)
            : DefaultFishingFrameDelay.TotalSeconds);

    /// <summary>
    /// 按离岸距误差把纵向修正拆成点按/短按/按住。
    /// 误差在 CoastlinePatrol 的 ±35 死区内时 vertical 本来就是 None，这里不再重复判断。
    /// </summary>
    internal static (VerticalPulseKind Kind, int Milliseconds) VerticalPulseFor(
        int absError, MovementKeys vertical)
    {
        if (vertical == MovementKeys.None)
            return (VerticalPulseKind.None, 0);
        return absError switch
        {
            <= 60 => (VerticalPulseKind.Tap, 60),
            <= 160 => (VerticalPulseKind.Short, 140),
            <= 260 => (VerticalPulseKind.Short, 220),
            _ => (VerticalPulseKind.Hold, 0)
        };
    }

    private async Task RunFishingAsync(CancellationToken cancellationToken, FishingRunLog? runLog = null)
    {
        var options = settings.Fishing ?? new();
        var nextFootprintClaimAt = options.FootprintClaimEnabled
            ? FootprintClaimSchedule.NextOccurrence(DateTime.Now, options.FootprintClaimTime)
            : DateTime.MaxValue;
        using var fish = options.AutoFind
            ? new FishingFishWorker(new YoloRoute(this, YoloModelKind.Fish, cancellationToken),
                cancellationToken, timing =>
                    Log(LogLevel.Normal, "钓鱼", $"咬钩后首帧找鱼（时点相对咬钩）｜" +
                        $"检测线程首见过门槛帧 {timing.FirstFrameSequence}：截图发布 {timing.FirstFrameCaptured.TotalMilliseconds:F0}ms，" +
                        $"取到 {timing.FirstFrameSeen.TotalMilliseconds:F0}ms" +
                        (timing.PendingFrameSequence is { } pending ? $"，旧任务帧 {pending} 未完成" : "，检测侧无待完成任务") +
                        $"｜推理帧 {timing.FrameSequence}：截图发布 {timing.FrameCaptured.TotalMilliseconds:F0}ms，" +
                        $"提交 {timing.Submitted.TotalMilliseconds:F0}ms，启动 {timing.Started.TotalMilliseconds:F0}ms，" +
                        $"完成 {timing.Finished.TotalMilliseconds:F0}ms" +
                        $"（提交后等 {(timing.Started - timing.Submitted).TotalMilliseconds:F0}ms，" +
                        $"执行 {(timing.Finished - timing.Started).TotalMilliseconds:F0}ms）" +
                        (timing.Scanned ? "" : "（无有效推理结果）")))
            : null;
        using var vision = options.Reel || options.Stamina || options.AutoFind || options.AutoPatrol ||
            options.MonthlyCard || options.FootprintClaimEnabled
            ? new FishingVision(Path.Combine(AppContext.BaseDirectory, "assets", "templates"),
                options.ReelVision, options.Reel, store.DataDirectory,
                toolDetectionEnabled: options.AutoPatrol || options.FootprintClaimEnabled,
                monthCardDetectionEnabled: options.MonthlyCard)
            : null;
        // 月卡检测由主循环调度；运行时与足迹领取共用输入暂停边界。
        using MonthCardWorker? monthCard = options.MonthlyCard
            ? new MonthCardWorker(
                () => capture.Latest.Frame,
                () => vision,
                () => SafeMode,
                message => Log(LogLevel.Normal, "钓鱼", message),
                Path.Combine(AppContext.BaseDirectory, "assets", "ocr"),
                cancellationToken,
                fishingInputGate)
            : null;
        var useCoast = options.PatrolMethod == PatrolMethod.Coastline;
        var coastOptions = options.Coastline ?? new();
        var cycle = new FishingCycle(options);
        var earlyFishAfterBite = PostBiteSearch.IsEnabled(options);
        (FishingStage Stage, long Sequence)? postBiteNextFrame = null;
        var castTarget = new FishingTargetTracker();
        FishCandidate? fishHeadAnalysisSource = null;
        double? fishHeadOffsetX = null;
        double? fishHeadOffsetY = null;
        (nint Window, uint ProcessId) castWindow = default;
        var lineOptions = options.WhiteLine ?? new();
        var findOptions = options.Find ?? new();
        using var detector = new FishingDetectionLoop(capture, fish,
            new YoloRoute(this, useCoast ? YoloModelKind.Coastline : YoloModelKind.WhiteLine, cancellationToken), vision,
            lineOptions, coastOptions, useCoast, cancellationToken, allowBackgroundInference: earlyFishAfterBite);
        using var mouseMotion = new MouseMotionController(coastOptions.MouseStepMilliseconds, fishingInputGate);
        using var keyboard = new KeyboardPulseController(fishingInputGate);
        this.mouseMotion = mouseMotion;
        this.keyboard = keyboard;
        string? lastModelError = null;
        WhiteLinePatrol? patrol = null;
        CoastlinePatrol? coast = null;
        var coastPatrolActive = false;
        var lastCoastPhase = string.Empty;
        // 本次寻路是否已经做过"压低视角"；停止寻路后复位，下次重新下压。
        var patrolPulledDown = false;
        var clock = Stopwatch.StartNew();
        var lastPatrolMode = (bool?)null;
        var alignEnteredAt = TimeSpan.Zero;
        var nextAlignDiagnostic = TimeSpan.Zero;
        var nextSearchDiagnostic = TimeSpan.Zero;
        // 找鱼诊断只在"卡住的原因"变化时打，外加 30 秒心跳，避免每 2 秒刷屏。
        string? lastSearchDiagnosticKey = null;
        var nextSearchHeartbeat = TimeSpan.Zero;
        var biteCaptureDelay = TimeSpan.FromMilliseconds(Math.Clamp(options.BiteCaptureIntervalMilliseconds,
            FishingOptions.MinimumBiteCaptureIntervalMilliseconds,
            FishingOptions.MaximumBiteCaptureIntervalMilliseconds));
        var redLineAllowedAt = TimeSpan.Zero;
        var redLineClicking = false;
        var nextBiteScan = TimeSpan.Zero;
        // 「无鱼等待」冷却已删除：收杆结束立刻允许寻路。
        // 唯一保留的冷却：巡线判定 Stop 后的 2 秒（见下方 FromSeconds(2)）。
        var searchCooldown = TimeSpan.Zero;
        var fishMuteUntil = TimeSpan.Zero;
        TimeSpan? navigationTabMissingSince = null;
        TimeSpan? navigationTabClickedAt = null;
        TimeSpan? navigationTabNextClickAt = null;
        TimeSpan? patrolStartedAt = null;
        var lastFishSeenAt = TimeSpan.MinValue;
        var lastNavigationTabCheckedAt = TimeSpan.MinValue;
        long confirmedStaminaTabAt = 0;
        using var postBiteView = earlyFishAfterBite && fish is not null
            ? new PostBiteViewWorker(options, fish, mouseMotion, fishingInputGate, () => capture.Latest.Frame,
                CanActAfterBite, () => !IsStaminaTabConfirmationPending(Volatile.Read(ref staminaEmptyAt),
                    Volatile.Read(ref confirmedStaminaTabAt), Stopwatch.GetTimestamp()),
                (target, x, y) => FishingInput.TryMove(target, x, y, SafeMode),
                coastOptions.MouseStepMilliseconds, cancellationToken,
                () => Log(LogLevel.Normal, "钓鱼", "咬钩后暂未发现可对准的鱼，已提前压低寻路视角，继续找鱼"),
                sample => LogWhiteLineRestart("咬钩后预调整", sample))
            : null;
        var lastFriendshipPromptCheckedAt = TimeSpan.MinValue;
        var dPulseHolding = false;
        var dPulseStartedAt = TimeSpan.Zero;
        var nextDPulseAt = TimeSpan.Zero;
        long sequence = 0;
        string? loggedNewCatchCue = null;
        var shimmerCatchRecorded = false;
        var nextNewCatchClick = TimeSpan.Zero;
        var redLineClickHoldMilliseconds = Math.Clamp(options.ReelVision.RedLineClickHoldMilliseconds,
            ReelVisionOptions.MinimumRedLineClickTimingMilliseconds, ReelVisionOptions.MaximumRedLineClickTimingMilliseconds);
        var redLineClickIntervalMilliseconds = Math.Clamp(options.ReelVision.RedLineClickIntervalMilliseconds,
            ReelVisionOptions.MinimumRedLineClickTimingMilliseconds, ReelVisionOptions.MaximumRedLineClickTimingMilliseconds);
        var currentCaptureDelay = DefaultFishingFrameDelay;
        TimeSpan? transientCaptureMissingSince = null;
        capture.SetFrameDelay(currentCaptureDelay);
        void ResetFishHeadCache()
        {
            fishHeadAnalysisSource = null;
            fishHeadOffsetX = null;
            fishHeadOffsetY = null;
        }
        void ClearPostBiteSearch() => postBiteView?.Cancel();
        void ResetCycle()
        {
            cycle.Reset(clock.Elapsed);
            ClearPostBiteSearch();
            postBiteNextFrame = null;
            castTarget.Reset();
            ResetFishHeadCache();
            castWindow = default;
            patrolPulledDown = false;
        }
        bool CanActAfterBite(CapturedFrame target) => !SafeMode && !fishingInputGate.IsPaused &&
            FishingInput.IsForeground(target);
        CapturedFrame? ActivePostBiteFrame(CapturedFrame target) =>
            capture.Latest.Frame is { } current &&
            (current.Window, current.ProcessId) == (target.Window, target.ProcessId) && CanActAfterBite(current)
                ? current : null;
        async Task<bool> AdvanceAfterBiteAsync(CapturedFrame recastTarget)
        {
            const MovementKeys keys = MovementKeys.Forward | MovementKeys.Left;
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (!fishingInputGate.TryRun(() =>
                    {
                        if (ActivePostBiteFrame(recastTarget) is not { } target)
                            return false;
                        input.SetMovement(target, keys, SafeMode);
                        return input.HeldMovement == keys;
                    }, out var pressed) || !pressed)
                    return false;

                var until = clock.Elapsed + TimeSpan.FromMilliseconds(PostBiteAdvanceMilliseconds);
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (ActivePostBiteFrame(recastTarget) is null || input.HeldMovement != keys)
                        return false;
                    var remaining = until - clock.Elapsed;
                    if (remaining <= TimeSpan.Zero)
                        break;
                    await Task.Delay(remaining < DefaultFishingFrameDelay ? remaining : DefaultFishingFrameDelay,
                        cancellationToken);
                }
            }
            finally
            {
                input.ReleaseForward();
            }
            return input.HeldMovement == MovementKeys.None;
        }
        void LogWhiteLineRestart(string phase, WhiteLineSample? sample) =>
            Log(LogLevel.Normal, "钓鱼", $"{phase}：白线失锁，重新转视角｜" +
                (sample is { } line ? $"白线角度 {line.Angle:F1}° 越界" : "未检出白线"));
        void EnterPostBitePatrol(bool viewPrepared, WhiteLinePatrol? whiteLinePatrol)
        {
            ResetNavigationTabGuard();
            patrol = whiteLinePatrol;
            patrolPulledDown = viewPrepared;
            searchCooldown = TimeSpan.Zero;
            Log(LogLevel.Normal, "钓鱼", "Tab 已恢复，没有可对准的鱼，进入寻路" +
                (whiteLinePatrol is null ? "" : $"｜沿用白线对准，搜索半径 {whiteLinePatrol.Radius}"));
        }
        bool ClickWithoutPostBiteTurn(Func<bool> click) =>
            postBiteView is null ? click() : postBiteView.ClickWithoutTurning(click);
        FishCandidate AttachFishHead(CapturedFrame currentFrame, FishCandidate candidate)
        {
            if (!options.FishHeadCast)
                return candidate with { HeadPoint = null };

            if (fishHeadAnalysisSource is not { } source || !SameFishBox(source, candidate))
            {
                FishingPoint? head;
                try
                {
                    head = FishHeadDetector.Find(currentFrame, candidate);
                }
                catch (OpenCvSharp.OpenCvSharpException)
                {
                    head = null;
                }
                fishHeadAnalysisSource = candidate;
                if (head is { } point)
                {
                    fishHeadOffsetX = (point.X - candidate.Point.X) / Math.Max(1, candidate.Width);
                    fishHeadOffsetY = (point.Y - candidate.Point.Y) / Math.Max(1, candidate.Height);
                }
                else
                {
                    fishHeadOffsetX = null;
                    fishHeadOffsetY = null;
                }
            }

            if (fishHeadOffsetX is not { } offsetX || fishHeadOffsetY is not { } offsetY)
                return candidate with { HeadPoint = null };

            var left = candidate.Point.X - candidate.Width / 2;
            var top = candidate.Point.Y - candidate.Height / 2;
            var right = candidate.Point.X + candidate.Width / 2;
            var bottom = candidate.Point.Y + candidate.Height / 2;
            return candidate with
            {
                HeadPoint = new FishingPoint(
                    Math.Clamp(candidate.Point.X + offsetX * candidate.Width, left, right),
                    Math.Clamp(candidate.Point.Y + offsetY * candidate.Height, top, bottom),
                    candidate.Point.ClassId)
            };
        }
        static bool SameFishBox(FishCandidate previous, FishCandidate current)
        {
            var width = Math.Min(previous.Width, current.Width);
            var height = Math.Min(previous.Height, current.Height);
            if (width < 1 || height < 1)
                return false;

            var centerDistance = Math.Sqrt(
                Math.Pow(previous.Point.X - current.Point.X, 2) +
                Math.Pow(previous.Point.Y - current.Point.Y, 2));
            return centerDistance <= Math.Max(24, Math.Min(width, height) * .65) &&
                Math.Abs(previous.Width - current.Width) <= Math.Max(20, width * .45) &&
                Math.Abs(previous.Height - current.Height) <= Math.Max(20, height * .45);
        }
        void ResetNavigationTabGuard()
        {
            navigationTabMissingSince = null;
            navigationTabClickedAt = null;
            navigationTabNextClickAt = null;
            lastNavigationTabCheckedAt = TimeSpan.MinValue;
        }
        void PauseCoastPatrol()
        {
            coast?.ResetNavigation();
            coastPatrolActive = false;
        }
        void ResetAfterScheduledAction()
        {
            ResetCycle();
            ResetNavigationTabGuard();
            patrol = null;
            PauseCoastPatrol();
            ReleasePatrolMovement();
            mouseMotion?.StopImmediate();
            keyboard?.StopAll();
            nextBiteScan = clock.Elapsed + TimeSpan.FromSeconds(2);
            isReeling = false;
        }
        void UpdateCaptureDelay(FishingStage stage)
        {
            var requestedDelay = stage == FishingStage.Bite
                ? biteCaptureDelay
                : DefaultFishingFrameDelay;
            if (requestedDelay == currentCaptureDelay)
                return;

            currentCaptureDelay = requestedDelay;
            capture.SetFrameDelay(requestedDelay);
        }
        bool PauseForTransientCaptureGap(CaptureResult result)
        {
            ClearPostBiteSearch();
            if (result.RetryDelay is null)
            {
                transientCaptureMissingSince = null;
                return false;
            }

            var firstTransientFrameGap = transientCaptureMissingSince is null;
            transientCaptureMissingSince ??= clock.Elapsed;
            if (capture.LastCapturedFrame is { } lastCapture)
                sequence = Math.Max(sequence, lastCapture.Sequence);
            if (clock.Elapsed - transientCaptureMissingSince.Value >= TransientCaptureGracePeriod)
                return false;

            ReleaseFishingInput();
            if (firstTransientFrameGap)
            {
                patrol = null;
                PauseCoastPatrol();
                SetPhase(ModuleId.Fishing, result.Reason ?? "等待截图");
            }
            return true;
        }
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                UpdateCaptureDelay(cycle.Stage);
                var frameStage = cycle.Stage;
                if (postBiteView?.Failure is { } viewError)
                    throw new InvalidOperationException($"咬钩后视角线程异常：{viewError.Message}", viewError);
                var needsFishDetection = frameStage is FishingStage.Search or FishingStage.Align or
                    FishingStage.Cast or FishingStage.Drag or FishingStage.Bite or FishingStage.Reel;
                var needPatrol = options.AutoPatrol && frameStage == FishingStage.Search &&
                    clock.Elapsed >= searchCooldown;
                // 记录「进入寻路」的时刻：起步后先给画面 300ms 稳定期，再开始 Tab 采样。
                if (needPatrol)
                {
                    patrolStartedAt ??= clock.Elapsed;
                    if (lastFishSeenAt == TimeSpan.MinValue)
                        lastFishSeenAt = clock.Elapsed;
                }
                else
                {
                    patrolStartedAt = null;
                    lastFishSeenAt = TimeSpan.MinValue;
                }
                if (SafeMode)
                    ResetNavigationTabGuard();
                var navigationTabRecovery = navigationTabMissingSince.HasValue;
                var patrolWarm = patrolStartedAt is { } patrolStarted &&
                    clock.Elapsed - patrolStarted >= NavigationTabWarmup;
                var staminaAt = Volatile.Read(ref staminaEmptyAt);
                var staminaTabConfirmationPending = IsStaminaTabConfirmationPending(
                    staminaAt, confirmedStaminaTabAt, Stopwatch.GetTimestamp());
                var footprintClaimDue = options.FootprintClaimEnabled &&
                    DateTime.Now >= nextFootprintClaimAt;
                // 体力耗尽后两秒内持续确认 Tab；其余阶段沿用原有 Tab 采样条件。
                var checkNavigationTab = !SafeMode &&
                    (options.AutoPatrol &&
                        (staminaTabConfirmationPending ||
                         frameStage == FishingStage.Search &&
                            ((needPatrol && patrolWarm) || navigationTabRecovery) ||
                         frameStage is FishingStage.Reel or FishingStage.Bite) ||
                     footprintClaimDue && frameStage == FishingStage.Search);
                var checkFriendshipPrompt = options.AutoPatrol && !staminaTabConfirmationPending &&
                    checkNavigationTab && frameStage != FishingStage.Bite;

                var live = capture.Latest;
                if (live.Frame is not { } liveFrame)
                {
                    if (PauseForTransientCaptureGap(live))
                    {
                        await Task.Delay(40, cancellationToken);
                        continue;
                    }

                    FishingPreview = null;
                    detector.Submit(new FishingDetectionRequest { Stage = frameStage });
                    ResetNavigationTabGuard();
                    ReleaseFishingInput();
                    patrol = null;
                    PauseCoastPatrol();
                    ResetCycle();
                    SetPhase(ModuleId.Fishing, live.Reason ?? "等待画面");
                    await Task.Delay(40, cancellationToken);
                    continue;
                }
                transientCaptureMissingSince = null;
                if (postBiteView?.Active == true &&
                    (frameStage != FishingStage.Reel || footprintClaimDue ||
                     !CanActAfterBite(liveFrame)))
                    ClearPostBiteSearch();
                if (ShouldWaitForFishingWindow(SafeMode, FishingInput.IsForeground(liveFrame), BackgroundReel))
                {
                    FishingPreview = null;
                    detector.Submit(new FishingDetectionRequest { Stage = frameStage });
                    ResetNavigationTabGuard();
                    ReleaseFishingInput();
                    patrol = null;
                    PauseCoastPatrol();
                    ResetCycle();
                    SetPhase(ModuleId.Fishing, "等待目标窗口回到前台");
                    await Task.Delay(100, cancellationToken);
                    continue;
                }

                var listen = options.Reel && frameStage == FishingStage.Search &&
                    clock.Elapsed >= nextBiteScan;
                var waitForBiteBeforeSearch = earlyFishAfterBite && frameStage == FishingStage.Bite &&
                    !footprintClaimDue && checkNavigationTab && CanActAfterBite(liveFrame);
                var detectFish = needsFishDetection && fish is not null;
                var inferPatrol = (needPatrol && !navigationTabRecovery) || waitForBiteBeforeSearch;
                var patrolModeNow = needPatrol && (patrol is not null || coast is not null);
                var showPreview = PreviewVisible;
                var radius = patrol?.Radius ?? lineOptions.OuterRadius;
                var confidence = GetInference(InferenceTask.Detection).Threshold / 100f;
                var detectionRequest = new FishingDetectionRequest
                {
                    Stage = frameStage,
                    DetectFish = detectFish,
                    DetectLine = !useCoast && inferPatrol,
                    DetectCoast = inferPatrol && useCoast,
                    BackgroundInference = waitForBiteBeforeSearch,
                    ListenForBite = listen,
                    DetectNavigationTab = checkNavigationTab,
                    DetectFriendshipPrompt = checkFriendshipPrompt,
                    ShowPreview = showPreview,
                    FishThreshold = frameStage == FishingStage.Drag
                        ? Math.Min(confidence, DragFishDetectionThreshold)
                        : confidence,
                    FloatThreshold = options.FloatThreshold / 100f,
                    AlternateFloatThreshold = options.AlternateFloatThreshold / 100f,
                    SearchRegion = detectFish ? findOptions.Region(patrolModeNow) : null,
                    OverlapThreshold = findOptions.OverlapThreshold,
                    IncludeFishCandidates = frameStage is FishingStage.Align or FishingStage.Cast or FishingStage.Drag,
                    LineThreshold = GetInference(InferenceTask.LineSegmentation).Threshold / 100f,
                    LineRadius = radius,
                    SafeMode = SafeMode,
                    FishModel = GetInference(InferenceTask.Detection),
                    LineModel = GetInference(InferenceTask.LineSegmentation),
                };
                detector.Submit(detectionRequest);

                // 咬钩阶段对时延最敏感，其余阶段放宽等待，避免检测慢时空转。
                var waitTimeout = frameStage is FishingStage.Bite or FishingStage.Reel
                    ? TimeSpan.FromMilliseconds(10)
                    : TimeSpan.FromMilliseconds(30);
                var snapshot = await detector.WaitAsync(sequence, waitTimeout, cancellationToken);
                if (snapshot is null)
                    continue;

                sequence = snapshot.FrameSequence;
                if (earlyFishAfterBite && snapshot.Stage != frameStage)
                    continue;
                if (postBiteNextFrame is { } next)
                {
                    if (snapshot.Stage != next.Stage || sequence <= next.Sequence)
                        continue;
                    postBiteNextFrame = null;
                }
                // A canceled pre-scan can still have a snapshot in flight.
                if (snapshot.PostBiteScan is not null && postBiteView?.Owns(snapshot) != true)
                    continue;
                var frame = snapshot.Frame;
                var currentCapture = capture.Latest;
                if (currentCapture.Frame is null)
                {
                    if (PauseForTransientCaptureGap(currentCapture))
                    {
                        await Task.Delay(40, cancellationToken);
                        continue;
                    }

                    ReleaseFishingInput();
                    ResetCycle();
                    continue;
                }
                if (snapshot.ModelError is { } modelError && modelError != lastModelError)
                {
                    lastModelError = modelError;
                    Log(LogLevel.Error, "推理", modelError);
                }
                if (frameStage is (FishingStage.Cast or FishingStage.Drag) &&
                    castWindow != (frame.Window, frame.ProcessId))
                {
                    ReleaseFishingInput();
                    ResetCycle();
                    continue;
                }
                WindowRegion? searchRegion = snapshot.SearchRegion;
                if (lastPatrolMode != patrolModeNow)
                {
                    lastPatrolMode = patrolModeNow;
                    var region = findOptions.Region(patrolModeNow);
                    Log(LogLevel.Normal, "钓鱼",
                        $"鱼检测区域切换为{(patrolModeNow ? "寻路带" : "全屏")}｜" +
                        $"{region.X},{region.Y} {region.Width}x{region.Height}");
                }
                var now = clock.Elapsed;
                var tabConfirmationPendingForSnapshot = IsStaminaTabConfirmationPending(
                    staminaAt, confirmedStaminaTabAt, snapshot.CapturedAt);
                // 窗口内的阴性样本只消费时间戳，不触发 Tab 缺失恢复流程。
                if (tabConfirmationPendingForSnapshot && checkNavigationTab &&
                    snapshot.CapturedAt >= staminaAt &&
                    snapshot.NavigationTabCheckedAt > lastNavigationTabCheckedAt &&
                    snapshot.NavigationTabVisible is { } tabVisibleDuringStaminaCheck)
                {
                    if (tabVisibleDuringStaminaCheck)
                    {
                        Volatile.Write(ref confirmedStaminaTabAt, staminaAt);
                        Log(LogLevel.Normal, "钓鱼", "体力补充后两秒内检测到右下角 Tab，已确认恢复");
                        if (frameStage is not (FishingStage.Search or FishingStage.Bite))
                            lastNavigationTabCheckedAt = snapshot.NavigationTabCheckedAt;
                    }
                    else
                    {
                        lastNavigationTabCheckedAt = snapshot.NavigationTabCheckedAt;
                    }
                }

                if (monthCard?.IsDue(DateTime.Now) == true)
                {
                    Log(LogLevel.Normal, "钓鱼", "月/季卡跳过时间已到，暂停钓鱼并开始搜索");
                    fishingInputGate.Pause(ReleaseFishingInput);
                    SetPhase(ModuleId.Fishing, "月/季卡跳过");
                    try
                    {
                        monthCard.RunScheduledSearch();
                        SetPhase(ModuleId.Fishing, "月/季卡跳过后等待");
                        await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
                        monthCard.CompleteScheduledRun(DateTime.Now);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception error)
                    {
                        Log(LogLevel.Error, "钓鱼",
                            $"月/季卡跳过失败，钓鱼保持暂停：{error.GetBaseException().Message}");
                        SetPhase(ModuleId.Fishing, "月/季卡跳过失败，已暂停");
                        await Task.Delay(Timeout.Infinite, cancellationToken);
                        throw;
                    }

                    ResetAfterScheduledAction();
                    fishingInputGate.Resume();
                    Log(LogLevel.Normal, "钓鱼", "月/季卡跳过完成，从找鱼阶段重新开始");
                    continue;
                }

                // A due appointment waits for a new, visible Tab sample in Search; consume it before
                // patrol, fish-cycle or Tab-recovery logic can issue another action from this frame.
                if (frameStage == FishingStage.Search && footprintClaimDue &&
                    checkNavigationTab &&
                    snapshot.NavigationTabStage == FishingStage.Search &&
                    snapshot.NavigationTabVisible == true &&
                    snapshot.NavigationTabCheckedAt > lastNavigationTabCheckedAt)
                {
                    lastNavigationTabCheckedAt = snapshot.NavigationTabCheckedAt;
                    if (capture.Latest.Frame is not { } claimFrame ||
                        claimFrame.Window != frame.Window || claimFrame.ProcessId != frame.ProcessId ||
                        !FishingInput.IsForeground(claimFrame))
                    {
                        ReleaseFishingInput();
                        ResetCycle();
                        continue;
                    }

                    Log(LogLevel.Normal, "钓鱼", "足迹领取时间已到且检测到新的寻路 Tab，暂停钓鱼输入");
                    fishingInputGate.Pause(ReleaseFishingInput);
                    SetPhase(ModuleId.Fishing, "足迹领取");
                    try
                    {
                        await RunScheduledFootprintClaimAsync(claimFrame, cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception error)
                    {
                        Log(LogLevel.Error, "钓鱼", $"足迹领取失败，钓鱼保持暂停：{error.GetBaseException().Message}");
                        SetPhase(ModuleId.Fishing, "足迹领取失败，已暂停");
                        await Task.Delay(Timeout.Infinite, cancellationToken);
                        throw;
                    }

                    nextFootprintClaimAt = FootprintClaimSchedule.NextOccurrence(
                        DateTime.Now, options.FootprintClaimTime);
                    ResetAfterScheduledAction();
                    fishingInputGate.Resume();
                    Log(LogLevel.Normal, "钓鱼", "足迹领取完成，从找鱼阶段重新开始");
                    continue;
                }

                // 白线巡逻：每 1 秒点按一次 D，按住时长由参数页「寻路 D 按住」决定。
                // 只有 A、S 都按住时才补 D；任一个松开就停发并释放。
                var dPulseWindow = options.PatrolMethod == PatrolMethod.WhiteLine && needPatrol && !SafeMode &&
                    FishingInput.IsAAndSHeld();
                if (dPulseWindow)
                {
                    if (!dPulseHolding && now >= nextDPulseAt)
                    {
                        dPulseHolding = input.PressDPulse();
                        dPulseStartedAt = now;
                        // 间隔不小于按住时长，避免还没松开就排下一次。
                        var interval = Math.Max(lineOptions.DPulseIntervalMilliseconds,
                            lineOptions.DPulseMilliseconds);
                        nextDPulseAt = now + TimeSpan.FromMilliseconds(interval);
                    }
                    if (dPulseHolding &&
                        now - dPulseStartedAt >= TimeSpan.FromMilliseconds(lineOptions.DPulseMilliseconds))
                    {
                        input.ReleaseDPulse();
                        dPulseHolding = false;
                    }
                }
                else if (dPulseHolding)
                {
                    input.ReleaseDPulse();
                    dPulseHolding = false;
                }
                var startPostBiteSearch = waitForBiteBeforeSearch && snapshot.Stage == FishingStage.Bite &&
                    snapshot.Observation.Bite && CanActAfterBite(frame);
                // Bite 命中 Tab 时结束等咬钩并重新抛竿，但提前找鱼已命中咬钩时优先收线。
                if (frameStage == FishingStage.Bite && checkNavigationTab && !startPostBiteSearch &&
                    snapshot.NavigationTabVisible == true &&
                    snapshot.NavigationTabCheckedAt > lastNavigationTabCheckedAt)
                {
                    lastNavigationTabCheckedAt = snapshot.NavigationTabCheckedAt;
                    if (capture.Latest.Frame is not { } tabClickFrame ||
                        tabClickFrame.Window != frame.Window || tabClickFrame.ProcessId != frame.ProcessId)
                    {
                        Log(LogLevel.Warning, "钓鱼", "等咬钩时识别到 Tab，但目标窗口已变化，跳过点击");
                        continue;
                    }

                    Log(LogLevel.Normal, "钓鱼", "等咬钩时识别到右下角 Tab，点击后等待 1 秒并重新抛竿");
                    input.Apply(tabClickFrame,
                        new FishingAction(ActionKind.PressLeft, ReelOnly: BackgroundReel), SafeMode, BackgroundReel);
                    try { await Task.Delay(50, cancellationToken); }
                    finally { input.ReleaseMouse(); }
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);

                    if (capture.Latest.Frame is not { } castFrame ||
                        castFrame.Window != frame.Window || castFrame.ProcessId != frame.ProcessId)
                    {
                        Log(LogLevel.Warning, "钓鱼", "Tab 点击后目标窗口已变化，返回找鱼阶段");
                        ResetCycle();
                        ResetNavigationTabGuard();
                        continue;
                    }

                    var castActions = cycle.RestartCast(clock.Elapsed);
                    castTarget.Reset();
                    ResetFishHeadCache();
                    castWindow = default;
                    ResetNavigationTabGuard();
                    UpdateCaptureDelay(cycle.Stage);
                    isReeling = false;
                    foreach (var action in castActions)
                        input.Apply(castFrame, action with { ReelOnly = BackgroundReel }, SafeMode, BackgroundReel);
                    SetPhase(ModuleId.Fishing, "抛竿");
                    if (cycle.LastTransition is { } tabRecastTransition)
                        LogFishingTransition(tabRecastTransition, "抛竿");
                    continue;
                }

                // 只有找鱼阶段处理「缺失 → 暂停/点击恢复」；收线阶段的采样只刷新可见性。
                if (frameStage == FishingStage.Search && options.AutoPatrol && checkNavigationTab &&
                    snapshot.NavigationTabVisible is { } tabVisible &&
                    snapshot.NavigationTabCheckedAt > lastNavigationTabCheckedAt)
                {
                    lastNavigationTabCheckedAt = snapshot.NavigationTabCheckedAt;
                    if (tabVisible)
                    {
                        if (navigationTabMissingSince.HasValue)
                        {
                            Log(LogLevel.Normal, "钓鱼", "寻路 Tab 已恢复，清空找鱼样本并继续");
                            ResetNavigationTabGuard();
                            ResetCycle();
                            patrol = null;
                            PauseCoastPatrol();
                            ReleasePatrolMovement();
                        }
                    }
                    else if (!tabConfirmationPendingForSnapshot)
                    {
                        if (!navigationTabMissingSince.HasValue)
                        {
                            navigationTabMissingSince = now;
                            Log(LogLevel.Normal, "钓鱼", "寻路时未检测到右下角 Tab，暂停巡路并继续确认");
                            patrol = null;
                            PauseCoastPatrol();
                            ReleasePatrolMovement();
                        }

                        if (navigationTabClickedAt is null &&
                            navigationTabMissingSince is { } missingSince &&
                            now - missingSince >= TimeSpan.FromSeconds(1))
                        {
                            navigationTabClickedAt = now;
                            navigationTabNextClickAt = now + TimeSpan.FromSeconds(NavigationTabRetrySeconds);
                            Log(LogLevel.Warning, "钓鱼", "右下角 Tab 连续缺失 1 秒，点击左键尝试恢复");
                            // 先看左键是否还按着：按着就先松开，等 400ms 让游戏收到抬起，再执行点击。
                            if (input.IsLeftHeld)
                            {
                                input.ReleaseMouse();
                                await Task.Delay(400, cancellationToken);
                            }
                            input.Apply(frame, new FishingAction(ActionKind.PressLeft), SafeMode, false);
                            try { await Task.Delay(50, cancellationToken); }
                            finally { input.ReleaseMouse(); }
                        }
                        else if (navigationTabClickedAt is { } clickedAt &&
                            now - clickedAt >= TimeSpan.FromSeconds(10))
                        {
                            Log(LogLevel.Error, "钓鱼", "左键点击后等待 10 秒，右下角 Tab 仍未恢复，停止钓鱼");
                            runLog?.SetStopReason("寻路 Tab 恢复失败，已停止钓鱼");
                            SetModuleRunning(ModuleId.Fishing, false);
                            throw new OperationCanceledException(cancellationToken);
                        }
                        else if (navigationTabNextClickAt is { } nextClickAt && now >= nextClickAt)
                        {
                            navigationTabNextClickAt = now + TimeSpan.FromSeconds(NavigationTabRetrySeconds);
                            Log(LogLevel.Warning, "钓鱼",
                                $"右下角 Tab 仍未恢复，间隔 {NavigationTabRetrySeconds} 秒再次点击左键");
                            input.ReleaseMouse();
                            input.Apply(frame, new FishingAction(ActionKind.PressLeft), SafeMode, false);
                            try { await Task.Delay(50, cancellationToken); }
                            finally { input.ReleaseMouse(); }
                        }
                    }
                }

                // 暂停只作用于找鱼阶段：拉线中点出「缺失」不能冻结收杆状态机。
                var navigationTabPaused = frameStage == FishingStage.Search && navigationTabMissingSince.HasValue;
                var detections = snapshot.Detections;
                var floatPosition = detections.Float;
                if (frameStage is FishingStage.Cast or FishingStage.Drag)
                {
                    var lockSchoolTarget = castTarget.IsSchoolTarget;
                    var allowSwitch = frameStage == FishingStage.Drag && !lockSchoolTarget &&
                        floatPosition.HasValue && !cycle.IsDragArrivalPending;
                    var candidates = detections.FishCandidates ?? [];
                    var targets = lockSchoolTarget
                        ? candidates
                        : FishSchoolGrouping.CollapseToTargets(candidates,
                            options.FishSchoolMinimumCount, options.FishSchoolCenterDistancePixels);
                    var selected = castTarget.Select(targets, now, allowSwitch,
                        candidate => cycle.IsAtDragArrival(candidate, floatPosition),
                        new FishingPoint(lineOptions.FeetX, lineOptions.FeetY, 0));
                    if (castTarget.LastSwitch is not null)
                    {
                        fishHeadAnalysisSource = null;
                        fishHeadOffsetX = null;
                        fishHeadOffsetY = null;
                    }
                    var selectedTarget = selected.HasValue && castTarget.CurrentTarget is { } current
                        ? AttachFishHead(frame, current)
                        : (FishCandidate?)null;
                    detections = detections with
                    {
                        Fish = selected,
                        SelectedFish = selectedTarget
                    };
                    if (castTarget.LastSwitch is { } change)
                        Log(LogLevel.Normal, "钓鱼",
                            $"拖漂换鱼｜原鱼 {change.PreviousScore:F2} → 新鱼 {change.NewScore:F2}｜持续领先 {change.LeadTime.TotalMilliseconds:F0} ms");
                }
                // 连续两次拖漂超限后静默找鱼 3 秒：期间当没看到鱼，人继续巡线走。
                var fishMuted = clock.Elapsed < fishMuteUntil;
                var fishPosition = fishMuted ? null : detections.Fish;
                var fishSighted = !fishMuted && cycle.HasRecentFishHit(now);
                var direction = snapshot.Direction;
                var patrolPreview = snapshot.Patrol;
                var coastObservation = snapshot.Coast;
                if (needPatrol && !navigationTabPaused && snapshot.LineReady && !fishSighted)
                {
                    CoastlineDecision decision;
                    if (coastObservation is { } observation)
                    {
                        coast ??= new CoastlinePatrol(coastOptions);
                        coastPatrolActive = true;
                        decision = coast.Update(observation, now, SafeMode);
                        if (decision.Phase != lastCoastPhase)
                        {
                            lastCoastPhase = decision.Phase;
                            // 只在换向或进入"找海岸/扫描海岸"时回报，避免绕码头阶段刷屏。
                            if (decision.DirectionChanged || decision.Phase is "寻找海岸" or "扫描海岸")
                                Log(LogLevel.Normal, "钓鱼", decision.Phase);
                        }
                    }
                    else if (useCoast)
                    {
                        // 海钓也可能拿到"上一轮没请求海岸检测"的滞后快照；此时原地等待，
                        // 不能退回白线巡线，否则状态栏会闪"寻找白线"，持续缺失还会误判白线丢失。
                        patrol = null;
                        decision = new(MovementKeys.None, 0, "等待海岸");
                    }
                    else
                    {
                        PauseCoastPatrol();
                        patrol ??= new WhiteLinePatrol(lineOptions);
                        var wasLocked = patrol.HasLineLock;
                        var white = patrol.Update(direction, now, SafeMode, options.LineTurn);
                        if (earlyFishAfterBite && wasLocked && white.Turn && !SafeMode)
                            LogWhiteLineRestart("正式寻路", direction);
                        decision = new(white.Keys,
                            white.Turn ? (white.TurnLeft ? -white.TurnAmount : white.TurnAmount) : 0,
                            white.Keys == MovementKeys.None ? "寻找白线" : "沿白线巡线", white.Stop);
                    }
                    if (!patrolPulledDown)
                    {
                        patrolPulledDown = true;
                        // 每次开始寻路前先把视角下压一次（位移减半，同样按 MouseScaleY 缩放），本帧不走位。
                        input.Apply(frame, new FishingAction(ActionKind.Move, 0, PostBiteViewWorker.PatrolViewDown(options)),
                            SafeMode, false);
                        if (!decision.Stop)
                            decision = new(MovementKeys.None, 0, "寻路前压低视角");
                    }
                    // 横向键（A/D）常按；纵向修正（W/S）按离岸距误差拆成点按/短按/按住，
                    // 由独立键盘线程执行，脉冲走完并等到新帧才继续判断。
                    var lateral = decision.Keys & (MovementKeys.Left | MovementKeys.Right);
                    var vertical = decision.Keys & (MovementKeys.Forward | MovementKeys.Back);
                    var gapError = coastObservation?.Gap is { } gapValue
                        ? (int)Math.Round(gapValue - coastOptions.ShoreGap)
                        : 0;
                    // 绕码头是定时序列，必须整段长按；白线模式的 S/A 也是持续巡线键。
                    // 只有海岸正常巡线才把 W/S 按离岸距拆成点按/短按。
                    var (pulseKind, pulseMs) = decision.DockDetour
                        ? (Kind: VerticalPulseKind.Hold, Milliseconds: 0)
                        : coastObservation is not null
                            ? VerticalPulseFor(Math.Abs(gapError), vertical)
                            : vertical == MovementKeys.None
                                ? (Kind: VerticalPulseKind.None, Milliseconds: 0)
                                : (Kind: VerticalPulseKind.Hold, Milliseconds: 0);
                    // 海钓寻路超过设定秒数没识别到鱼：按巡路方向水平挪一下鼠标，换个视角再找。
                    if (useCoast && !SafeMode && fish is not null)
                    {
                        if (snapshot.Detections.Fish is not null)
                        {
                            lastFishSeenAt = now;
                        }
                        else if (now - lastFishSeenAt >= TimeSpan.FromSeconds(coastOptions.NoFishNudgeSeconds))
                        {
                            var nudgeDirection = coastOptions.Direction switch
                            {
                                CoastlineDirection.Left => -1,
                                CoastlineDirection.Right => 1,
                                _ => (decision.Keys & MovementKeys.Left) != 0 ? -1 : 1
                            };
                            FishingInput.MoveRelativeMouse(
                                nudgeDirection * Math.Max(1, coastOptions.NoFishNudgePixels), 0);
                            lastFishSeenAt = now;
                        }
                    }
                    keyboard?.Drive(new MovementIntent(
                        lateral, vertical, pulseKind, pulseMs, snapshot.FrameSequence,
                        !SafeMode && FishingInput.IsForeground(frame)));
                    patrolMovementUntil = 0;

                    // 转向交给独立鼠标线程：主循环只给速度，线程按发送周期平滑发出。
                    // 安全模式完全不控制键鼠：转向速度恒为零。
                    if (!SafeMode && decision.Turn != 0)
                    {
                        mouseMotion?.SetTargetSpeed(PatrolTurnSpeed(decision.Turn, options.MouseScaleX,
                            lastCoastTurnAt == TimeSpan.Zero ? null : now - lastCoastTurnAt));
                        lastCoastTurnAt = now;
                    }
                    else
                    {
                        lastCoastTurnAt = now;
                        mouseMotion?.SetTargetSpeed(0);
                    }
                    if (decision.Stop)
                    {
                        Log(LogLevel.Warning, "钓鱼", $"{decision.Phase}，已停止巡线");
                        keyboard?.StopAll();
                        mouseMotion?.StopImmediate();
                        patrol = null;
                        PauseCoastPatrol();
                        searchCooldown = now + TimeSpan.FromSeconds(2);
                        patrolPulledDown = false;
                    }
                    // 开了奔跑就全程按住 Shift：含纯 W/S 岸距修正，也含绕码头的 S/D/W 序列。
                    // 只有停止巡线（decision.Stop）或安全模式才松。
                    keyboard?.SetSprint(!SafeMode && options.Sprint && !decision.Stop);
                    SetPhase(ModuleId.Fishing, decision.Phase);
                }
                else if (patrol is not null || coastPatrolActive)
                {
                    var stopReason = !needPatrol
                        ? frameStage == FishingStage.Search ? "检测冷却中" : "已离开找鱼阶段"
                        : !snapshot.LineReady ? "巡线模型未就绪" : "已检测到目标";
                    Log(LogLevel.Normal, "钓鱼",
                        $"停止{(useCoast ? "海岸巡逻" : "白线巡线")}（{stopReason}）");
                    patrol = null;
                    PauseCoastPatrol();
                    ReleasePatrolMovement();   // 内部 StopAll 会一并松开 Shift
                    // 巡线退出时必须把鼠标目标速度清零，否则会保持最后一次转向速度一直横移。
                    mouseMotion?.StopImmediate();
                    patrolPulledDown = false;
                }
                else
                {
                    if (postBiteView?.Active != true)
                        mouseMotion?.StopImmediate();
                    keyboard?.StopAll();
                }

                var stage = cycle.Stage;
                if (stage != FishingStage.Reel)
                {
                    loggedNewCatchCue = null;
                    shimmerCatchRecorded = false;
                }
                var biteRecognitionElapsed = snapshot.BiteRecognitionElapsed;
                // 拖漂阶段可能已重新选定目标鱼，状态机必须看到筛选后的坐标。
                var observed = snapshot.Observation with
                {
                    Fish = fishPosition,
                    Float = floatPosition,
                    FishTarget = detections.SelectedFish
                };
                var biteDetectedAt = observed.Bite ? snapshot.CapturedAt : (long?)null;
                cancellationToken.ThrowIfCancellationRequested();
                var activeCapture = capture.Latest;
                if (activeCapture.Frame is not { } active ||
                    active.Window != frame.Window || active.ProcessId != frame.ProcessId)
                {
                    ReleaseFishingInput();
                    if (PauseForTransientCaptureGap(activeCapture))
                    {
                        await Task.Delay(40, cancellationToken);
                        continue;
                    }

                    ResetCycle();
                    continue;
                }
                if (PreviewVisible && showPreview)
                    FishingPreview = new(frame, detections, patrolPreview, direction, coastObservation?.Heading,
                        radius, Environment.TickCount64, searchRegion);
                now = clock.Elapsed;
                if (runLog is not null && runLog.ObserveRedLine(stage, observed.RedLine))
                    Log(LogLevel.Normal, "钓鱼", "检测到红线");
                if (runLog is not null && stage == FishingStage.Reel &&
                    observed.NewCatchCue is { } cue && loggedNewCatchCue is null)
                {
                    loggedNewCatchCue = cue;
                    Log(LogLevel.Normal, "钓鱼", $"新收获对话模板命中：{cue}，开始点击识别区域");
                }
                if (stage == FishingStage.Reel && observed.ShimmerDetected && !shimmerCatchRecorded)
                {
                    shimmerCatchRecorded = true;
                    RecordShimmerScreenshot(LatestRecognizedFish ?? "未识别鱼种", frame);
                }
                FishingAction[] actions = navigationTabPaused ? [] : cycle.Tick(observed, now);
                // 连续两次拖漂超限：状态机把阶段切到寻路；这里同步停找鱼 3 秒，人照常巡线走。
                if (cycle.LastTransition is { Reason: FishingTransitionReason.DragLimit } &&
                    cycle.Stage == FishingStage.Search)
                {
                    fishMuteUntil = clock.Elapsed + FishSearchMute;
                    Log(LogLevel.Normal, "钓鱼", "连续两次拖漂超限，转入寻路并暂停找鱼 3 秒");
                }
                var transition = navigationTabPaused ? null : cycle.LastTransition;

                if (stage == FishingStage.Align && cycle.Stage == FishingStage.Cast)
                {
                    var targets = FishSchoolGrouping.CollapseToTargets(detections.FishCandidates ?? [],
                        options.FishSchoolMinimumCount, options.FishSchoolCenterDistancePixels);
                    castTarget.Select(targets, now, allowSwitch: false,
                        preferredOrigin: new FishingPoint(lineOptions.FeetX, lineOptions.FeetY, 0));
                    castWindow = (frame.Window, frame.ProcessId);
                }
                if (stage is (FishingStage.Cast or FishingStage.Drag) &&
                    cycle.Stage is not (FishingStage.Cast or FishingStage.Drag))
                {
                    castTarget.Reset();
                    ResetFishHeadCache();
                    castWindow = default;
                }
                TimeSpan? bitePressElapsed = null;
                if (transition is { Reason: FishingTransitionReason.BiteDetected } &&
                    biteDetectedAt is { } detectedAt && actions.Length == 1 &&
                    actions[0].Kind == ActionKind.PressLeft)
                {
                    input.Apply(frame, actions[0], SafeMode, BackgroundReel);
                    bitePressElapsed = Stopwatch.GetElapsedTime(detectedAt);
                    actions = [];
                    if (startPostBiteSearch)
                    {
                        var reelEnteredAt = now;
                        postBiteView?.Begin(frame, detectedAt,
                            detectionRequest with { SearchRegion = findOptions.Region(false) },
                            () => clock.Elapsed - reelEnteredAt);
                    }
                }
                var postBiteDestination = PostBiteDestination.Original;
                if (stage == FishingStage.Reel && cycle.Stage == FishingStage.Search && postBiteView is { } view)
                {
                    var handoff = view.FinishReel(snapshot, transition?.Reason);
                    postBiteDestination = handoff.Destination;
                    if (postBiteDestination != PostBiteDestination.Original)
                    {
                        // Finish the reel input before giving the camera or the movement keys to the next stage.
                        foreach (var action in actions)
                            input.Apply(frame, action, SafeMode, BackgroundReel);
                        actions = [];
                        if (postBiteDestination == PostBiteDestination.Align)
                            cycle.AlignAfterBite(now);
                        else if (postBiteDestination == PostBiteDestination.Search)
                            EnterPostBitePatrol(handoff.ViewPrepared, handoff.Patrol);
                        postBiteNextFrame = (cycle.Stage, active.Sequence);
                    }
                }
                UpdateCaptureDelay(cycle.Stage);
                if (stage != FishingStage.Search && cycle.Stage == FishingStage.Search)
                    nextBiteScan = now + TimeSpan.FromSeconds(2);
                if (stage == FishingStage.Search && cycle.Stage == FishingStage.Reel)
                {
                    ReleasePatrolMovement();
                    patrol = null;
                    PauseCoastPatrol();
                }
                isReeling = cycle.Stage is FishingStage.Bite or FishingStage.Reel;
                var phase = cycle.Stage switch
                {
                    FishingStage.Search when postBiteDestination == PostBiteDestination.Advance => "抛竿前向左前方移动",
                    FishingStage.Search when postBiteDestination == PostBiteDestination.Search => "寻路",
                    FishingStage.Search when footprintClaimDue => "等待寻路 Tab",
                    FishingStage.Search when navigationTabPaused => "等待 Tab 恢复",
                    FishingStage.Search when patrol is not null || coastPatrolActive => phases.GetValueOrDefault(ModuleId.Fishing, "寻路"),
                    FishingStage.Search when options.AutoFind => "找鱼",
                    FishingStage.Search when options.Reel => "等待咬钩",
                    FishingStage.Search when options.AutoPatrol => "等待寻路",
                    FishingStage.Search => "待命",
                    FishingStage.Align => "调整视角",
                    FishingStage.Cast => "抛竿",
                    FishingStage.Drag => "拖动水漂",
                    FishingStage.Bite => "等待咬钩",
                    _ => observed.LowStamina ? "等待体力恢复" :
                        postBiteView?.Phase == "咬钩后寻找白线" && !observed.NewCatch
                            ? "收线并寻找白线" : "收线"
                };
                SetPhase(ModuleId.Fishing, phase);
                if (runLog is not null && transition is { } loggedTransition)
                    LogFishingTransition(loggedTransition, phase, biteRecognitionElapsed, bitePressElapsed);
                if (postBiteDestination == PostBiteDestination.Advance)
                {
                    if (await AdvanceAfterBiteAsync(frame))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        fishingInputGate.TryRun(() =>
                        {
                            if (ActivePostBiteFrame(frame) is not { } recastFrame)
                                return;

                            castTarget.Reset();
                            ResetFishHeadCache();
                            castWindow = (recastFrame.Window, recastFrame.ProcessId);
                            postBiteNextFrame = (FishingStage.Cast, recastFrame.Sequence);
                            ResetNavigationTabGuard();
                            foreach (var action in cycle.RestartCast(clock.Elapsed, afterBite: true))
                                input.Apply(recastFrame, action, SafeMode, false);
                        });
                    }
                    if (cycle.Stage == FishingStage.Cast)
                    {
                        SetPhase(ModuleId.Fishing, "抛竿");
                        if (cycle.LastTransition is { } postBiteTransition)
                            LogFishingTransition(postBiteTransition, "抛竿");
                    }
                    else
                        SetPhase(ModuleId.Fishing, "找鱼");
                    continue;
                }
                if (cycle.Stage == FishingStage.Align)
                {
                    if (stage != FishingStage.Align)
                        alignEnteredAt = now;
                    if (now >= nextAlignDiagnostic)
                    {
                        nextAlignDiagnostic = now + TimeSpan.FromSeconds(2);
                        var target = observed.Fish;
                        var percent = target is { } located ? located.X / 19.2 : double.NaN;
                        var inRange = target is { } sample && FishingCycle.IsInCastRange(options, sample.X);
                        var stalled = now - alignEnteredAt;
                        Log(stalled > TimeSpan.FromSeconds(3) ? LogLevel.Warning : LogLevel.Normal, "钓鱼",
                            $"调整视角｜停留 {stalled.TotalSeconds:F1}s｜" +
                            $"鱼 {(target is { } found ? $"x={found.X:F0} 位置={percent:F1}%" : "未检出")}｜" +
                            $"到位区间 {options.LeftStart}-{options.LeftEnd}/{options.RightStart}-{options.RightEnd}｜" +
                            $"居中={(cycle.IsCentered ? "是" : "否")} 区间内={(inRange ? "是" : "否")}｜" +
                            $"到位计时 {(cycle.AlignmentReadySince is { } ready ? $"{(now - ready).TotalMilliseconds:F0}ms" : "无")}");
                    }
                }
                else
                {
                    nextAlignDiagnostic = TimeSpan.Zero;
                    if (cycle.Stage != FishingStage.Search)
                    {
                        lastSearchDiagnosticKey = null;
                        nextSearchHeartbeat = TimeSpan.Zero;
                    }
                    if (cycle.Stage == FishingStage.Search && options.AutoFind && now >= nextSearchDiagnostic)
                    {
                        nextSearchDiagnostic = now + TimeSpan.FromSeconds(2);
                        var area = searchRegion is { } region
                            ? $"{region.X},{region.Y} {region.Width}x{region.Height}"
                            : "未检测";
                        var samples = cycle.SearchWindowSamples;
                        var hits = cycle.SearchWindowHits;
                        var hitRate = samples == 0 ? 0 : hits * 100 / samples;
                        var span = cycle.SearchWindowSpan(now);
                        var spread = cycle.SearchHitSpread;
                        var blocking = observed.Fish is null
                            ? "当前帧无目标"
                            : hits < 2
                                ? $"命中 {hits} 帧，需≥2"
                                : hits * 2 < samples
                                    ? $"命中率 {hitRate}%，需≥50%"
                                    : span < TimeSpan.FromMilliseconds(FishingCycle.ConfirmSpanMilliseconds)
                                        ? $"观察 {span.TotalMilliseconds:F0}ms，需≥{FishingCycle.ConfirmSpanMilliseconds}ms"
                                        : "条件已满足";
                        var patrolState = patrol is not null || coastPatrolActive
                            ? "进行中"
                            : !needPatrol && searchCooldown > now
                                ? $"冷却{(searchCooldown - now).TotalSeconds:F0}s"
                                : !snapshot.LineReady ? "模型未就绪" : "未启用";
                        var find = options.Find ?? new();
                        var (sightingSamples, sightingHits) = cycle.SightingWindowCounts(now);
                        var sightingRate = sightingSamples == 0 ? 0 : sightingHits * 100 / sightingSamples;
                        var sighting = fishSighted
                            ? $"已看到鱼(停巡线) {sightingHits}/{sightingSamples}"
                            : $"{find.SightingWindowMilliseconds}ms 内 {sightingHits}/{sightingSamples}" +
                            $"({sightingRate}%)，需≥{find.SightingHitPercent}%";
                        var key = $"{blocking}|{patrolState}|{fishSighted}";
                        if (key != lastSearchDiagnosticKey || now >= nextSearchHeartbeat)
                        {
                            lastSearchDiagnosticKey = key;
                            nextSearchHeartbeat = now + TimeSpan.FromSeconds(30);
                            Log(LogLevel.Normal, "钓鱼",
                                $"找鱼｜检测区 {area}｜" +
                                $"目标 {(observed.Fish is { } seed ? $"x={seed.X:F0} y={seed.Y:F0}" : "未检出")}｜" +
                                $"1秒采样 {samples}帧(跨度{span.TotalMilliseconds:F0}ms) 跳动{spread:F0}px｜{blocking}｜" +
                                $"巡线 {patrolState}｜停巡线 {sighting}");
                        }
                    }
                }
                // 红线消失后重置循环，下次红线出现时重新从“松手等 interval”开始。
                if (!observed.RedLine)
                    redLineClicking = false;
                foreach (var action in actions)
                {
                    if (action.Kind == ActionKind.ClickLeft)
                    {
                        if (action.ReelOnly)
                        {
                            // 红线循环：出现后先松手等 interval，再按下 hold，松开后重新等 interval。
                            // 首次出现同样要走这段等待，不在第一帧就点。
                            if (!redLineClicking)
                            {
                                redLineClicking = true;
                                redLineAllowedAt = now + TimeSpan.FromMilliseconds(redLineClickIntervalMilliseconds);
                            }
                            if (now < redLineAllowedAt)
                                continue;
                        }
                        if (action.X > 1)
                            await Task.Delay(30, cancellationToken);
                        var clickAttempted = false;
                        for (var click = 0; click < Math.Max(1, action.X); click++)
                        {
                            if (click != 0)
                                await Task.Delay(redLineClickIntervalMilliseconds, cancellationToken);
                            cancellationToken.ThrowIfCancellationRequested();
                            if (capture.Latest.Frame is not { } clickFrame || clickFrame.Window != frame.Window ||
                                clickFrame.ProcessId != frame.ProcessId)
                                break;
                            input.Apply(frame, action with { Kind = ActionKind.PressLeft }, SafeMode, BackgroundReel);
                            clickAttempted = true;
                            try { await Task.Delay(redLineClickHoldMilliseconds, cancellationToken); }
                            finally { input.ReleaseMouse(); }
                        }
                        // 从这一组松开的那一刻起，重新等待 interval 才允许下一次按下。
                        if (action.ReelOnly && clickAttempted)
                            redLineAllowedAt = clock.Elapsed + TimeSpan.FromMilliseconds(redLineClickIntervalMilliseconds);
                    }
                    else if (action.Kind == ActionKind.ClickNewCatchRegion)
                    {
                        if (now < nextNewCatchClick || SafeMode)
                            continue;
                        if (capture.Latest.Frame is not { } clickFrame || clickFrame.Window != frame.Window ||
                            clickFrame.ProcessId != frame.ProcessId)
                            continue;

                        ClickWithoutPostBiteTurn(() => input.ClickRegion(frame, FishingVision.NewCatchRegion, SafeMode,
                            backgroundClick: action.ReelOnly && BackgroundReel));
                        nextNewCatchClick = clock.Elapsed +
                            TimeSpan.FromMilliseconds(NextNewCatchClickIntervalMilliseconds());
                    }
                    else if (action.Kind == ActionKind.Forward)
                    {
                        // 动作里的 X > 0 表示这次 W 的自定义时长；0 走默认短按时长。
                        var holdMilliseconds = action.X > 0 ? action.X : options.ForwardMilliseconds;
                        if (!SafeMode && FishingInput.IsForeground(frame))
                            keyboard?.HoldFor(MovementKeys.Forward, holdMilliseconds);
                        try { await Task.Delay(holdMilliseconds, cancellationToken); }
                        finally { keyboard?.StopAll(); }
                        // W 松开后停一拍，等视角落稳再继续横移微调。
                        await Task.Delay(ForwardSettleMilliseconds, cancellationToken);
                    }
                    else
                    {
                        // 对准鱼、拖漂、下压视角等一次性鼠标移动：直接 SendInput 一次到位，
                        // 不经过用于巡线和白线预转的 MouseMotionController。
                        var adjusted = action.Kind == ActionKind.Move ? action with
                        {
                            X = (int)Math.Clamp(action.X * options.MouseScaleX, -1000, 1000),
                            Y = (int)Math.Clamp(action.Y * options.MouseScaleY, -1000, 1000)
                        } : action;
                        input.Apply(frame, adjusted, SafeMode, BackgroundReel);
                        // 到位补移动后等 33ms 再执行下一条（松手）：同一帧连发时游戏可能来不及应用位移。
                        if (action.DelayAfterMoveMilliseconds > 0)
                            await Task.Delay(action.DelayAfterMoveMilliseconds, cancellationToken);
                    }
                }
                if (checkFriendshipPrompt &&
                    snapshot.FriendshipPromptVisible is { } friendshipPromptVisible &&
                    snapshot.FriendshipPromptCheckedAt > lastFriendshipPromptCheckedAt)
                {
                    lastFriendshipPromptCheckedAt = snapshot.FriendshipPromptCheckedAt;
                    if (friendshipPromptVisible)
                    {
                        if (capture.Latest.Frame is { } friendshipClickFrame &&
                            friendshipClickFrame.Window == frame.Window &&
                            friendshipClickFrame.ProcessId == frame.ProcessId)
                        {
                            var clicked = ClickWithoutPostBiteTurn(() => input.ClickRegion(friendshipClickFrame,
                                FishingVision.FriendshipPromptClickRegion, SafeMode, BackgroundReel));
                            Log(clicked ? LogLevel.Normal : LogLevel.Warning, "钓鱼",
                                clicked
                                    ? "结成挚友图标命中，已点击 (1595,190)"
                                    : "结成挚友图标命中，但点击 (1595,190) 未执行");
                        }
                        else
                        {
                            Log(LogLevel.Warning, "钓鱼", "结成挚友图标命中，但目标窗口已变化，跳过点击");
                        }
                    }
                }
            }
        }
        finally
        {
            ClearPostBiteSearch();
            capture.SetFrameDelay(DefaultFishingFrameDelay);
            FishingPreview = null;
            ReleaseFishingInput();
            fishingInputGate.Resume();
        }
    }

    private string FishingStartMessage()
    {
        var options = FishingOptions;
        var steps = new List<string>(8);
        if (options.AutoPatrol)
            steps.Add(options.PatrolMethod == PatrolMethod.Coastline ? "海岸环行" : "白线巡线");
        if (options.AutoPatrol && options.Sprint) steps.Add("奔跑");
        if (options.AutoFind) steps.Add("找鱼");
        if (options.Cast) steps.Add("抛竿");
        if (options.Reel) steps.Add("收线");
        if (options.Stamina) steps.Add("体力检测");
        if (options.MonthlyCard) steps.Add("月/季卡跳过");
        if (options.FootprintClaimEnabled) steps.Add("足迹领取");
        return $"已启动｜模板：{SelectedFishingTemplate ?? "未选择"}｜安全模式：{(SafeMode ? "开启" : "关闭")}" +
            $"｜启用项：{(steps.Count == 0 ? "无" : string.Join(" - ", steps))}";
    }

    private void LogFishingTransition(
        FishingTransition transition, string phase, TimeSpan? biteRecognitionElapsed = null,
        TimeSpan? bitePressElapsed = null)
    {
        var message = transition.Reason switch
        {
            FishingTransitionReason.FishLocated => "已稳定检测到目标，开始调整视角",
            FishingTransitionReason.FishLost => $"目标丢失，返回{phase}",
            FishingTransitionReason.DragFishLost => $"鱼消失时水漂仍在 1.5n 范围内，松手进入{phase}",
            FishingTransitionReason.DragFishLostTimeout => $"鱼消失超过 1.5 秒未恢复，松手返回{phase}",
            FishingTransitionReason.CastDisabled => $"抛竿未启用，返回{phase}",
            FishingTransitionReason.CastAligned => "目标已到位，进入抛竿阶段",
            FishingTransitionReason.FloatLocated => "已检测到水漂，进入拖漂阶段",
            FishingTransitionReason.FloatTimeout => "未检测到水漂，退回调整视角",
            FishingTransitionReason.ApproachNeeded => "连续 3 次未等到水漂，重新面向鱼并凑近后再抛",
            FishingTransitionReason.FloatLost => $"水漂丢失，返回{phase}",
            FishingTransitionReason.DragUnverified or FishingTransitionReason.DragAligned =>
                $"拖漂阶段结束，进入{phase}",
            FishingTransitionReason.DragLimit => $"拖漂达到调整上限，返回{phase}",
            FishingTransitionReason.BiteDetected when biteRecognitionElapsed is { } recognition &&
                bitePressElapsed is { } press =>
                $"检测到咬钩，识别耗时{recognition.TotalMilliseconds:F0}ms，按键投递延迟{press.TotalMilliseconds:F1}ms，进入{phase}",
            FishingTransitionReason.BiteDetected when biteRecognitionElapsed is { } recognition =>
                $"检测到咬钩，识别耗时{recognition.TotalMilliseconds:F0}ms，进入{phase}",
            FishingTransitionReason.BiteDetected when bitePressElapsed is { } press =>
                $"检测到咬钩，按键投递延迟{press.TotalMilliseconds:F1}ms，进入{phase}",
            FishingTransitionReason.BiteDetected => $"检测到咬钩，进入{phase}",
            FishingTransitionReason.BiteTimeout => $"未检测到咬钩，返回{phase}",
            FishingTransitionReason.TabRecast => "等待 1 秒结束，重新进入抛竿阶段",
            FishingTransitionReason.PostBiteRecast => $"咬钩后已对准鱼，Tab 恢复后已按 W+A {PostBiteAdvanceMilliseconds}ms，跳过寻路抛竿",
            FishingTransitionReason.NewCatch => $"识别到新收获｜对话模板：{transition.Evidence ?? "未知"}｜返回{phase}",
            FishingTransitionReason.ToolVisible => "收线阶段结束",
            FishingTransitionReason.ReelTimeout => $"收线超时，返回{phase}｜未确认收获",
            _ => phase
        };
        var level = transition.Reason is FishingTransitionReason.FloatTimeout or FishingTransitionReason.DragLimit
            or FishingTransitionReason.DragFishLostTimeout or FishingTransitionReason.ReelTimeout
            ? LogLevel.Warning : LogLevel.Normal;
        Log(level, "钓鱼", message);
    }

    internal sealed class FishingRunLog
    {
        private bool redLineDetected;
        private string? stopReason;

        public bool ObserveRedLine(FishingStage stage, bool detected)
        {
            var currentDetection = stage == FishingStage.Reel && detected;
            var shouldLog = currentDetection && !redLineDetected;
            redLineDetected = currentDetection;
            return shouldLog;
        }

        public void SetStopReason(string reason) => stopReason = reason;

        public string Summary(string result) => stopReason ?? result;
    }

    private void CheckFishingInput(CapturedFrame? frame)
    {
        if (patrolMovementUntil != 0 && Environment.TickCount64 >= patrolMovementUntil)
            ReleasePatrolMovement();
        if (SafeMode || frame is null)
            ReleaseFishingInput();
        else if (!FishingInput.IsForeground(frame))
        {
            ReleasePatrolMovement();   // 内部 StopAll 会一并松开 Shift
            mouseMotion?.StopImmediate();
            if (!(isReeling && BackgroundReel))
                input.ReleaseMouse();
        }
    }

    private void ReleaseFishingInput()
    {
        patrolMovementUntil = 0;
        keyboard?.StopAll();
        mouseMotion?.StopImmediate();
        input.ReleaseAll();
        isReeling = false;
    }

    private void ReleasePatrolMovement()
    {
        patrolMovementUntil = 0;
        keyboard?.StopAll();
    }

    private void SetFishingModelSettings(Settings candidate)
    {
        var previous = settings;
        settings = candidate;
        if (!SameModel(previous.Fish, candidate.Fish))
            fishingFishModels.Invalidate();
        if (!SameModel(previous.Line, candidate.Line) ||
            previous.Fishing?.PatrolMethod != candidate.Fishing?.PatrolMethod ||
            previous.Fishing?.Coastline?.Model != candidate.Fishing?.Coastline?.Model)
            fishingNavigationModels.Invalidate();

        static bool SameModel(InferenceOptions before, InferenceOptions after) =>
            before.Backend == after.Backend && string.Equals(before.Model, after.Model, StringComparison.OrdinalIgnoreCase);
    }

    private FishingModelCache<YoloModel>.Lease OpenYoloModel(YoloModelKind kind, string model, Backend backend,
        CancellationToken cancellationToken, bool reuseTensorRt = false)
    {
        var label = YoloModelLabel(kind);
        var requested = string.IsNullOrWhiteSpace(model) ? "自动选择" : model;
        var startedAt = Stopwatch.GetTimestamp();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var settings = this.ResolveYolo(kind, model, backend);
            var fileName = Path.GetFileName(settings.Path);
            var cache = reuseTensorRt && settings.Backend == OnnxBackend.TensorRT
                ? kind switch
                {
                    YoloModelKind.Fish => fishingFishModels,
                    YoloModelKind.WhiteLine or YoloModelKind.Coastline => fishingNavigationModels,
                    _ => null
                }
                : null;
            var reused = false;
            var loaded = cache is null
                ? new FishingModelCache<YoloModel>.Lease(Load(inferenceCancellationToken: null))
                : cache.Rent(FishingModelKey.FromFile(settings.Path), () => Load(fishingModelShutdown.Token), out reused);
            Log(LogLevel.Normal, "模型",
                $"{label}{(reused ? "已复用" : "加载完成")}：{fileName}（{settings.Backend}），" +
                $"耗时 {Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds:F0} ms");
            return loaded;

            YoloModel Load(CancellationToken? inferenceCancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Log(LogLevel.Normal, "模型", $"开始加载{label}：{requested}（{backend}）");
                return new(settings.Path, settings.Backend, settings.CacheDirectory, cancellationToken, inferenceCancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            Log(LogLevel.Warning, "模型", $"{label}加载已取消：{requested}（{backend}）");
            throw;
        }
        catch (Exception error)
        {
            Log(LogLevel.Error, "模型",
                $"{label}加载失败：{requested}（{backend}），" +
                $"耗时 {Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds:F0} ms：" +
                error.GetBaseException().Message);
            throw;
        }
    }

    private static string YoloModelLabel(YoloModelKind kind) => kind switch
    {
        YoloModelKind.Fish => "找鱼模型",
        YoloModelKind.WhiteLine => "白线模型",
        YoloModelKind.Coastline => "海岸线模型",
        YoloModelKind.Keng => "砖位模型",
        _ => "YOLO 模型"
    };

    internal sealed class YoloRoute(WorkingSession session, YoloModelKind kind, CancellationToken cancellationToken) : IDisposable
    {
        private Task<FishingModelCache<YoloModel>.Lease>? pending;
        private FishingModelCache<YoloModel>.Lease? active;
        private (string Model, Backend Backend)? requested;
        public (string Model, Backend Backend)? Current { get; private set; }
        public YoloModel? Model => active?.Model;

        public Exception? Poll(InferenceOptions options)
        {
            var choice = (options.Model, options.Backend);
            if (pending is { IsCompleted: true } loaded)
            {
                pending = null;
                if (requested != choice)
                {
                    DisposeResult(loaded);
                }
                else if (loaded.IsCompletedSuccessfully)
                {
                    active?.Dispose();
                    active = loaded.Result;
                    Current = choice;
                }
                else
                {
                    return loaded.Exception?.GetBaseException() ?? new TaskCanceledException(loaded);
                }
            }

            if (pending is null && Current != choice)
            {
                requested = choice;
                pending = Task.Run(() => session.OpenYoloModel(kind, choice.Model, choice.Backend, cancellationToken,
                        reuseTensorRt: true),
                    cancellationToken);
            }
            return null;
        }

        public void Dispose()
        {
            active?.Dispose();
            if (pending is not null)
                _ = pending.ContinueWith(DisposeResult, CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        private static void DisposeResult(Task<FishingModelCache<YoloModel>.Lease> task)
        {
            if (task.IsCompletedSuccessfully)
                task.Result.Dispose();
            else
                _ = task.Exception;
        }
    }
}
