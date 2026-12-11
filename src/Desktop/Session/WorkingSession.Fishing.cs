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
    /// <summary>调整视角里短按 W 松开后的停顿，让视角落稳再继续微调。</summary>
    private const int ForwardSettleMilliseconds = 100;
    /// <summary>进入寻路阶段后先等画面稳定，再开始右下角 Tab 采样，避免起步瞬间误判缺失。</summary>
    private static readonly TimeSpan NavigationTabWarmup = TimeSpan.FromSeconds(1);
    /// <summary>检测到体力耗尽后，暂停右下角 Tab 采样的时长：这段游戏提示会顶掉 Tab。</summary>
    private static readonly TimeSpan StaminaTabQuietPeriod = TimeSpan.FromSeconds(5);
    /// <summary>Esc 的键盘扫描码。</summary>
    private const ushort EscapeScanCode = 0x01;
    /// <summary>月卡搜图的截图检查间隔。</summary>
    private static readonly TimeSpan MonthCardScanInterval = TimeSpan.FromMilliseconds(100);
    /// <summary>05:59:00–05:59:59 视为当天的触发窗口，过点则等次日。</summary>
    private static readonly TimeSpan MonthCardTriggerWindow = TimeSpan.FromMinutes(1);
    private readonly FishingInput input = new();
    private MouseMotionController? mouseMotion;
    private KeyboardPulseController? keyboard;
    private TimeSpan lastCoastTurnAt;
    private long patrolMovementUntil;
    private bool isReeling;

    internal static int NextNewCatchClickIntervalMilliseconds() => Random.Shared.Next(200, 601);

    internal static bool ShouldWaitForFishingWindow(bool safeMode, bool isForeground, bool backgroundReel) =>
        !safeMode && !isForeground && !backgroundReel;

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
        using var fish = options.AutoFind ? new YoloRoute(this, YoloModelKind.Fish, cancellationToken) : null;
        using var vision = options.Reel || options.Stamina || options.AutoFind || options.AutoPatrol ||
            options.MonthlyCard
            ? new FishingVision(Path.Combine(AppContext.BaseDirectory, "assets", "templates"),
                options.ReelVision, options.Reel, store.DataDirectory,
                toolDetectionEnabled: options.AutoPatrol,
                monthCardDetectionEnabled: options.MonthlyCard,
                jumpDetectionEnabled: options.AutoPatrol && options.PatrolMethod == PatrolMethod.WhiteLine)
            : null;
        var useCoast = options.PatrolMethod == PatrolMethod.Coastline;
        var coastOptions = options.Coastline ?? new();
        using var line = new YoloRoute(this, useCoast ? YoloModelKind.Coastline : YoloModelKind.WhiteLine, cancellationToken);
        var cycle = new FishingCycle(options);
        var castTarget = new FishingTargetTracker();
        (nint Window, uint ProcessId) castWindow = default;
        var lineOptions = options.WhiteLine ?? new();
        var findOptions = options.Find ?? new();
        using var detector = new FishingDetectionLoop(capture, fish, line, vision,
            lineOptions, coastOptions, useCoast, cancellationToken);
        using var mouseMotion = new MouseMotionController(coastOptions.MouseStepMilliseconds);
        using var keyboard = new KeyboardPulseController();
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
        TimeSpan? navigationTabMissingSince = null;
        TimeSpan? navigationTabClickedAt = null;
        TimeSpan? navigationTabNextClickAt = null;
        TimeSpan? patrolStartedAt = null;
        var lastNavigationTabCheckedAt = TimeSpan.MinValue;
        var lastJumpCheckedAt = TimeSpan.MinValue;
        var dPulseHolding = false;
        var dPulseStartedAt = TimeSpan.Zero;
        var nextDPulseAt = TimeSpan.Zero;
        long sequence = 0;
        string? loggedNewCatchCue = null;
        var nextNewCatchClick = TimeSpan.Zero;
        var redLineClickHoldMilliseconds = Math.Clamp(options.ReelVision.RedLineClickHoldMilliseconds,
            ReelVisionOptions.MinimumRedLineClickTimingMilliseconds, ReelVisionOptions.MaximumRedLineClickTimingMilliseconds);
        var redLineClickIntervalMilliseconds = Math.Clamp(options.ReelVision.RedLineClickIntervalMilliseconds,
            ReelVisionOptions.MinimumRedLineClickTimingMilliseconds, ReelVisionOptions.MaximumRedLineClickTimingMilliseconds);
        var currentCaptureDelay = DefaultFishingFrameDelay;
        TimeSpan? transientCaptureMissingSince = null;
        // 严格按 05:59 触发：启动时已过点则排到次日，正常钓鱼照常运行，到点再暂停并搜图。
        var monthCardAt = options.MonthlyCard ? NextMonthCardScanAt(DateTime.Now) : (DateTime?)null;
        var monthCardSearching = false;
        var monthCardForegroundWarningLogged = false;
        capture.SetFrameDelay(currentCaptureDelay);
        void ResetCycle()
        {
            cycle.Reset(clock.Elapsed);
            castTarget.Reset();
            castWindow = default;
            patrolPulledDown = false;
        }
        void ResetNavigationTabGuard()
        {
            navigationTabMissingSince = null;
            navigationTabClickedAt = null;
            navigationTabNextClickAt = null;
            lastNavigationTabCheckedAt = TimeSpan.MinValue;
            lastJumpCheckedAt = TimeSpan.MinValue;
        }
        void PauseCoastPatrol()
        {
            coast?.ResetNavigation();
            coastPatrolActive = false;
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
                var needsFishDetection = frameStage is FishingStage.Search or FishingStage.Align or
                    FishingStage.Cast or FishingStage.Drag;
                var needPatrol = options.AutoPatrol && frameStage == FishingStage.Search &&
                    clock.Elapsed >= searchCooldown;
                // 记录「进入寻路」的时刻：起步后先给画面 1 秒稳定期，再开始 Tab 采样。
                if (needPatrol)
                    patrolStartedAt ??= clock.Elapsed;
                else
                    patrolStartedAt = null;
                if (SafeMode)
                    ResetNavigationTabGuard();
                var navigationTabRecovery = navigationTabMissingSince.HasValue;
                var patrolWarm = patrolStartedAt is { } patrolStarted &&
                    clock.Elapsed - patrolStarted >= NavigationTabWarmup;
                // 体力刚耗尽时游戏提示会顶掉右下角 Tab，5 秒内不采样，避免误判缺失后暂停巡路。
                var staminaAt = Volatile.Read(ref staminaEmptyAt);
                var staminaTabQuiet = staminaAt != 0 &&
                    Stopwatch.GetElapsedTime(staminaAt) < StaminaTabQuietPeriod;
                // 拉线阶段也采样 Tab（只刷新可见性，用于收杆结束回到找鱼时立刻拿到新鲜结果）；
                // 找鱼阶段照旧按 needPatrol/恢复态决定。
                var checkNavigationTab = !SafeMode && options.AutoPatrol && !staminaTabQuiet &&
                    (frameStage == FishingStage.Search &&
                        ((needPatrol && patrolWarm) || navigationTabRecovery) ||
                     frameStage == FishingStage.Reel);
                // 白线巡线时，Tab 采样同一拍里顺带搜「跳」提示；搜到就按空格。
                var checkJump = checkNavigationTab && options.PatrolMethod == PatrolMethod.WhiteLine;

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
                var wallClock = DateTime.Now;
                var monthCardDue = monthCardAt is { } monthCardTarget &&
                    wallClock >= monthCardTarget && wallClock < monthCardTarget + MonthCardTriggerWindow;
                if (options.MonthlyCard && (monthCardSearching || monthCardDue))
                {
                    if (!monthCardSearching)
                    {
                        if (SafeMode)
                        {
                            monthCardAt = wallClock.Date.AddDays(1).AddHours(5).AddMinutes(59);
                            Log(LogLevel.Warning, "钓鱼", "安全模式已开启，本次月卡跳过未执行");
                        }
                        else
                        {
                            monthCardSearching = true;
                            var region = options.ReelVision.MonthCardRegion;
                            Log(LogLevel.Normal, "钓鱼",
                                $"月卡跳过：{wallClock:HH:mm:ss} 开始循环搜索｜" +
                                $"范围 {region.X},{region.Y} {region.Width}x{region.Height}");
                            ReleaseFishingInput();
                            patrol = null;
                            PauseCoastPatrol();
                        }
                    }

                    if (monthCardSearching)
                    {
                        if (SafeMode)
                        {
                            SetPhase(ModuleId.Fishing, "搜索月卡（安全模式暂停）");
                            await Task.Delay(MonthCardScanInterval, cancellationToken);
                            continue;
                        }

                        if (vision?.DetectMonthCard(liveFrame) == true)
                        {
                            if (!FishingInput.IsForeground(liveFrame))
                            {
                                if (!monthCardForegroundWarningLogged)
                                {
                                    monthCardForegroundWarningLogged = true;
                                    Log(LogLevel.Warning, "钓鱼", "已检测到月卡，等待游戏窗口回到前台后再按 Esc");
                                }
                                SetPhase(ModuleId.Fishing, "月卡已出现，等待游戏前台");
                                await Task.Delay(MonthCardScanInterval, cancellationToken);
                                continue;
                            }

                            var hitAt = DateTime.Now;
                            await PressEscapeTwiceAsync(cancellationToken);
                            Log(LogLevel.Normal, "钓鱼",
                                $"月卡跳过：{hitAt:yyyy-MM-dd HH:mm:ss} 检测到月卡并已按两次 Esc，结束搜图");
                            monthCardAt = wallClock.Date.AddDays(1).AddHours(5).AddMinutes(59);
                            monthCardSearching = false;
                            monthCardForegroundWarningLogged = false;
                            ReleaseFishingInput();
                            ResetCycle();
                            SetPhase(ModuleId.Fishing, "月卡已处理");
                            await Task.Delay(300, cancellationToken);
                            continue;
                        }

                        SetPhase(ModuleId.Fishing, "搜索月卡");
                        await Task.Delay(MonthCardScanInterval, cancellationToken);
                        continue;
                    }
                }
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

                var listen = options.Reel && frameStage == FishingStage.Search && clock.Elapsed >= nextBiteScan;
                var patrolModeNow = needPatrol && (patrol is not null || coast is not null);
                var showPreview = PreviewVisible;
                var radius = patrol?.Radius ?? lineOptions.OuterRadius;
                var confidence = GetInference(InferenceTask.Detection).Threshold / 100f;
                detector.Submit(new FishingDetectionRequest
                {
                    Stage = frameStage,
                    DetectFish = needsFishDetection && fish is not null,
                    DetectLine = needPatrol && !navigationTabRecovery && !useCoast && line is not null,
                    DetectCoast = needPatrol && !navigationTabRecovery && useCoast && line is not null,
                    ListenForBite = listen,
                    DetectNavigationTab = checkNavigationTab,
                    DetectJump = checkJump,
                    ShowPreview = showPreview,
                    FishThreshold = frameStage == FishingStage.Drag
                        ? Math.Min(confidence, DragFishDetectionThreshold)
                        : confidence,
                    FloatThreshold = options.FloatThreshold / 100f,
                    AlternateFloatThreshold = options.AlternateFloatThreshold / 100f,
                    SearchRegion = needsFishDetection && fish is not null ? findOptions.Region(patrolModeNow) : null,
                    OverlapThreshold = findOptions.OverlapThreshold,
                    IncludeFishCandidates = frameStage is FishingStage.Align or FishingStage.Cast or FishingStage.Drag,
                    LineThreshold = GetInference(InferenceTask.LineSegmentation).Threshold / 100f,
                    LineRadius = radius,
                    SafeMode = SafeMode,
                    FishModel = GetInference(InferenceTask.Detection),
                    LineModel = GetInference(InferenceTask.LineSegmentation),
                });

                // 咬钩阶段对时延最敏感，其余阶段放宽等待，避免检测慢时空转。
                var waitTimeout = frameStage is FishingStage.Bite or FishingStage.Reel
                    ? TimeSpan.FromMilliseconds(10)
                    : TimeSpan.FromMilliseconds(30);
                var snapshot = await detector.WaitAsync(sequence, waitTimeout, cancellationToken);
                if (snapshot is null)
                    continue;

                sequence = snapshot.FrameSequence;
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
                // 白线寻路：与 Tab 同一拍搜到「跳」提示就按空格，按检测戳去重，避免同一拍重复发键。
                if (checkJump && snapshot.JumpVisible == true &&
                    snapshot.NavigationTabCheckedAt > lastJumpCheckedAt)
                {
                    lastJumpCheckedAt = snapshot.NavigationTabCheckedAt;
                    if (input.PressSpace())
                        Log(LogLevel.Normal, "钓鱼", "白线寻路检测到「跳」提示，已按空格");
                }
                // 只有找鱼阶段才处理「缺失 → 暂停/点击恢复」；拉线阶段的采样只更新可见性，不动状态机。
                if (frameStage == FishingStage.Search && checkNavigationTab &&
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
                    else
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
                            input.ReleaseMouse();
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
                        candidate => cycle.IsAtDragArrival(candidate, floatPosition));
                    detections = detections with
                    {
                        Fish = selected,
                        SelectedFish = selected.HasValue ? castTarget.CurrentTarget : null
                    };
                    if (castTarget.LastSwitch is { } change)
                        Log(LogLevel.Normal, "钓鱼",
                            $"拖漂换鱼｜原鱼 {change.PreviousScore:F2} → 新鱼 {change.NewScore:F2}｜持续领先 {change.LeadTime.TotalMilliseconds:F0} ms");
                }
                var fishPosition = detections.Fish;
                var fishSighted = cycle.HasRecentFishHit(now);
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
                        var white = patrol.Update(direction, now, SafeMode, options.LineTurn);
                        decision = new(white.Keys,
                            white.Turn ? (white.TurnLeft ? -options.LineTurn : options.LineTurn) : 0,
                            white.Keys == MovementKeys.None ? "寻找白线" : "沿白线巡线", white.Stop);
                    }
                    if (!patrolPulledDown)
                    {
                        patrolPulledDown = true;
                        // 每次开始寻路前先把视角下压一次（与"调整视角"同一动作量，同样按 MouseScaleY 缩放），本帧不走位。
                        input.Apply(frame, new FishingAction(ActionKind.Move, 0,
                            (int)Math.Clamp(FishingCycle.InitialDown * options.MouseScaleY, -1000, 1000)),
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
                    keyboard?.Drive(new MovementIntent(
                        lateral, vertical, pulseKind, pulseMs, snapshot.FrameSequence,
                        !SafeMode && FishingInput.IsForeground(frame)));
                    patrolMovementUntil = 0;

                    // 转向交给独立鼠标线程：主循环只给速度，线程按发送周期平滑发出。
                    // 安全模式完全不控制键鼠：转向速度恒为零。
                    if (!SafeMode && decision.Turn != 0)
                    {
                        var turnDelta = lastCoastTurnAt == TimeSpan.Zero
                            ? 0.033
                            : Math.Max(0.016, (now - lastCoastTurnAt).TotalSeconds);
                        lastCoastTurnAt = now;
                        mouseMotion?.SetTargetSpeed(
                            decision.Turn * options.MouseScaleX * CoastTurnScale / turnDelta);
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
                    mouseMotion?.StopImmediate();
                    keyboard?.StopAll();
                }

                var stage = cycle.Stage;
                if (stage != FishingStage.Reel)
                    loggedNewCatchCue = null;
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
                FishingAction[] actions = navigationTabPaused ? [] : cycle.Tick(observed, now);
                var transition = navigationTabPaused ? null : cycle.LastTransition;

                if (stage == FishingStage.Align && cycle.Stage == FishingStage.Cast)
                {
                    var targets = FishSchoolGrouping.CollapseToTargets(detections.FishCandidates ?? [],
                        options.FishSchoolMinimumCount, options.FishSchoolCenterDistancePixels);
                    castTarget.Select(targets, now, allowSwitch: false);
                    castWindow = (frame.Window, frame.ProcessId);
                }
                if (stage is (FishingStage.Cast or FishingStage.Drag) &&
                    cycle.Stage is not (FishingStage.Cast or FishingStage.Drag))
                {
                    castTarget.Reset();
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
                    _ => observed.LowStamina ? "等待体力恢复" : "收线"
                };
                SetPhase(ModuleId.Fishing, phase);
                if (runLog is not null && transition is { } loggedTransition)
                    LogFishingTransition(loggedTransition, phase, biteRecognitionElapsed, bitePressElapsed);
                if (cycle.Stage == FishingStage.Align)
                {
                    if (stage != FishingStage.Align)
                        alignEnteredAt = now;
                    if (now >= nextAlignDiagnostic)
                    {
                        nextAlignDiagnostic = now + TimeSpan.FromSeconds(2);
                        var target = observed.Fish;
                        var percent = target is { } located ? located.X / 19.2 : double.NaN;
                        var inRange = target is { } sample &&
                            (sample.X / 19.2 >= options.LeftStart && sample.X / 19.2 <= options.LeftEnd ||
                             sample.X / 19.2 >= options.RightStart && sample.X / 19.2 <= options.RightEnd);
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

                        input.ClickRegion(frame, FishingVision.NewCatchRegion, SafeMode,
                            backgroundClick: action.ReelOnly && BackgroundReel);
                        nextNewCatchClick = clock.Elapsed +
                            TimeSpan.FromMilliseconds(NextNewCatchClickIntervalMilliseconds());
                    }
                    else if (action.Kind == ActionKind.Forward)
                    {
                        // 动作里的 X > 0 表示这次 W 的自定义时长（凑近那一步 200ms）；0 走默认短按时长。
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
                        // 不经过 MouseMotionController 的 8ms 顺滑。只有巡线的 decision.Turn 走顺滑。
                        var adjusted = action.Kind == ActionKind.Move ? action with
                        {
                            X = (int)Math.Clamp(action.X * options.MouseScaleX, -1000, 1000),
                            Y = (int)Math.Clamp(action.Y * options.MouseScaleY, -1000, 1000)
                        } : action;
                        input.Apply(frame, adjusted, SafeMode, BackgroundReel);
                    }
                }
            }
        }
        finally
        {
            capture.SetFrameDelay(DefaultFishingFrameDelay);
            FishingPreview = null;
            ReleaseFishingInput();
        }
    }

    /// <summary>下一个 05:59：当天窗口内算当天，过点则排到次日。</summary>
    private static DateTime NextMonthCardScanAt(DateTime now)
    {
        var today = now.Date.AddHours(5).AddMinutes(59);
        return now < today + MonthCardTriggerWindow ? today : today.AddDays(1);
    }

    private static async Task PressEscapeTwiceAsync(CancellationToken cancellationToken)
    {
        await PressEscapeAsync(cancellationToken);
        await Task.Delay(1500, cancellationToken);
        await PressEscapeAsync(cancellationToken);
    }

    private static async Task PressEscapeAsync(CancellationToken cancellationToken)
    {
        FishingInput.SendKey(EscapeScanCode, up: false);
        try { await Task.Delay(30, cancellationToken); }
        finally { FishingInput.SendKey(EscapeScanCode, up: true); }
    }

    private string FishingStartMessage()
    {
        var options = FishingOptions;
        var steps = new List<string>(6);
        if (options.AutoPatrol)
            steps.Add(options.PatrolMethod == PatrolMethod.Coastline ? "海岸环行" : "白线巡线");
        if (options.AutoPatrol && options.Sprint) steps.Add("奔跑");
        if (options.AutoFind) steps.Add("找鱼");
        if (options.Cast) steps.Add("抛竿");
        if (options.Reel) steps.Add("收线");
        if (options.Stamina) steps.Add("体力检测");
        if (options.MonthlyCard) steps.Add("月卡跳过");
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

    private YoloModel OpenYoloModel(YoloModelKind kind, string model, Backend backend, CancellationToken cancellationToken)
    {
        var label = YoloModelLabel(kind);
        var requested = string.IsNullOrWhiteSpace(model) ? "自动选择" : model;
        Log(LogLevel.Normal, "模型", $"开始加载{label}：{requested}（{backend}）");
        var startedAt = Stopwatch.GetTimestamp();
        try
        {
            var settings = this.ResolveYolo(kind, model, backend);
            var loaded = new YoloModel(settings.Path, settings.Backend, settings.CacheDirectory, cancellationToken);
            Log(LogLevel.Normal, "模型",
                $"{label}加载完成：{Path.GetFileName(settings.Path)}（{settings.Backend}），" +
                $"耗时 {Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds:F0} ms");
            return loaded;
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
        _ => "YOLO 模型"
    };

    internal sealed class YoloRoute(WorkingSession session, YoloModelKind kind, CancellationToken cancellationToken) : IDisposable
    {
        private Task<YoloModel>? pending;
        private (string Model, Backend Backend)? requested;
        public (string Model, Backend Backend)? Current { get; private set; }
        public YoloModel? Model { get; private set; }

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
                    Model?.Dispose();
                    Model = loaded.Result;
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
                pending = Task.Run(() => session.OpenYoloModel(kind, choice.Model, choice.Backend, cancellationToken),
                    cancellationToken);
            }
            return null;
        }

        public void Dispose()
        {
            Model?.Dispose();
            if (pending is not null)
                _ = pending.ContinueWith(DisposeResult, TaskScheduler.Default);
        }

        private static void DisposeResult(Task<YoloModel> task)
        {
            if (task.IsCompletedSuccessfully)
                task.Result.Dispose();
            else
                _ = task.Exception;
        }
    }
}
