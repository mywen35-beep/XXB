using System.Diagnostics;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;
using XXB.Core.Runtime;
using XXB.Windows.Inference;

namespace XXB.Desktop.Session;

/// <summary>
/// 一次检测请求。主循环每轮发布一份最新请求，检测线程按最新一份执行。
/// 记录在构造完成后才发布，发布后不再修改，可安全跨线程读取。
/// </summary>
internal sealed record FishingDetectionRequest
{
    public FishingStage Stage { get; init; }
    public bool DetectFish { get; init; }
    public bool DetectLine { get; init; }
    public bool DetectCoast { get; init; }
    public bool BackgroundInference { get; init; }
    public bool ListenForBite { get; init; }
    public bool DetectNavigationTab { get; init; }
    public bool DetectFriendshipPrompt { get; init; }
    public bool ShowPreview { get; init; }
    public float FishThreshold { get; init; }
    public float FloatThreshold { get; init; }
    public float AlternateFloatThreshold { get; init; }
    public WindowRegion? SearchRegion { get; init; }
    public int OverlapThreshold { get; init; }
    public bool IncludeFishCandidates { get; init; }
    public float LineThreshold { get; init; }
    public int LineRadius { get; init; }
    public bool SafeMode { get; init; }
    public InferenceOptions? FishModel { get; init; }
    public InferenceOptions? LineModel { get; init; }
}

/// <summary>
/// 检测线程产出的不可变快照，带帧序号与产出时刻。主循环只读快照，不接触模型与推理对象。
/// </summary>
internal sealed record FishingDetectionSnapshot(
    long FrameSequence,
    long CapturedAt,
    TimeSpan ProducedAt,
    CapturedFrame Frame,
    FishingDetections Detections,
    WhiteLineSample? Direction,
    CoastlineObservation? Coast,
    FishingFrame Observation,
    PatrolPreview? Patrol,
    WindowRegion? SearchRegion,
    bool LineReady,
    TimeSpan? BiteRecognitionElapsed,
    bool? NavigationTabVisible,
    TimeSpan NavigationTabCheckedAt,
    bool? FriendshipPromptVisible,
    TimeSpan FriendshipPromptCheckedAt,
    string? ModelError)
{
    public FishingStage Stage { get; init; }
    public FishingStage? NavigationTabStage { get; init; }
    public PostBiteFishScan? PostBiteScan { get; init; }
    public bool PostBiteFishScanDeferred => PostBiteScan is not null && !PostBiteFishFound.HasValue;
    public bool? PostBiteFishFound { get; init; }
    public bool PostBiteWhiteLineScanned { get; init; }
}

/// <summary>
/// 钓鱼检测线程。常规阶段合并同帧结果；提前找鱼时，模板快照独立于模型发布。
/// </summary>
internal sealed class FishingDetectionLoop : IDisposable
{
    private readonly SharedCapture capture;
    private readonly FishingFishWorker? fish;
    private readonly WorkingSession.YoloRoute? line;
    private readonly FishingVision? vision;
    private readonly WhiteLineOptions lineOptions;
    private readonly CoastlineOptions coastOptions;
    private readonly bool useCoast;
    private readonly bool allowBackgroundInference;
    private readonly CancellationToken cancellationToken;
    private readonly Func<CapturedFrame, int, WhiteLineSample?>? findWhiteLine;
    private readonly Func<CapturedFrame, CoastlineObservation?>? findCoastline;
    private readonly Func<CapturedFrame, FishingStage, FishingFrame>? observeCues;
    private readonly FishingFrameWorker<PatrolInference>? patrolWorker;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Thread worker;
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly SemaphoreSlim published = new(0, 1);

    private FishingDetectionRequest request = new();
    private FishingDetectionSnapshot? latest;
    private long lastSequence = -1;
    private sealed record Pending<TResult>(FishingDetectionSnapshot Cues, Task<TResult> Task, long SubmittedAt = 0);
    private readonly record struct PatrolInference(WhiteLineSample? Direction, CoastlineObservation? Coast,
        PatrolPreview? Preview, bool Ready, string? ModelError, bool ScannedLine);
    private Pending<FishInference>? pendingFish;
    private Pending<PatrolInference>? pendingPatrol;
    private TimeSpan nextBiteScan;
    private TimeSpan nextNavigationTabScan;
    private bool? navigationTabVisible;
    private TimeSpan navigationTabCheckedAt;
    private FishingStage? navigationTabStage;
    private TimeSpan nextFriendshipPromptScan;
    private bool? friendshipPromptVisible;
    private TimeSpan friendshipPromptCheckedAt;
    private Exception? failure;
    private volatile bool disposed;

    public FishingDetectionLoop(SharedCapture capture, FishingFishWorker? fish, WorkingSession.YoloRoute? line,
        FishingVision? vision, WhiteLineOptions lineOptions,
        CoastlineOptions coastOptions, bool useCoast, CancellationToken cancellationToken,
        Func<CapturedFrame, int, WhiteLineSample?>? findWhiteLine = null,
        Func<CapturedFrame, CoastlineObservation?>? findCoastline = null,
        Func<CapturedFrame, FishingStage, FishingFrame>? observeCues = null,
        bool allowBackgroundInference = false)
    {
        this.capture = capture;
        this.fish = fish;
        this.line = line;
        this.vision = vision;
        this.lineOptions = lineOptions;
        this.coastOptions = coastOptions;
        this.useCoast = useCoast;
        this.allowBackgroundInference = allowBackgroundInference;
        this.cancellationToken = cancellationToken;
        this.findWhiteLine = findWhiteLine;
        this.findCoastline = findCoastline;
        this.observeCues = observeCues;
        if (line is not null || findWhiteLine is not null || findCoastline is not null)
            patrolWorker = new("XXB fishing patrol inference", DetectPatrol, cancellationToken, line);
        worker = new Thread(Run) { IsBackground = true, Name = "XXB fishing detection" };
        worker.Start();
    }

    /// <summary>最新快照；尚未产出时为 null。</summary>
    public FishingDetectionSnapshot? Latest => Volatile.Read(ref latest);

    /// <summary>检测线程致命异常；由主循环每轮检查并抛出。</summary>
    public Exception? Failure => Volatile.Read(ref failure);

    /// <summary>替换最新请求并唤醒检测线程。</summary>
    public void Submit(FishingDetectionRequest next)
    {
        Volatile.Write(ref request, next);
        Release();
    }

    private void Release()
    {
        if (wake.CurrentCount != 0)
            return;

        try { wake.Release(); }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    private void ReleasePublished()
    {
        if (published.CurrentCount != 0)
            return;

        try { published.Release(); }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// 等待一份比 <paramref name="afterSequence"/> 更新的快照。
    /// 超时返回 false，让主循环有机会刷新请求与输入保活。
    /// </summary>
    public async Task<FishingDetectionSnapshot?> WaitAsync(long afterSequence, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (true)
        {
            if (Failure is { } error)
                throw new InvalidOperationException($"钓鱼检测线程异常：{error.Message}", error);

            var snapshot = Latest;
            if (snapshot is not null && snapshot.FrameSequence != afterSequence)
                return snapshot;

            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0)
                return null;

            try { await published.WaitAsync((int)Math.Min(remaining, 50), cancellationToken); }
            catch (ObjectDisposedException) { return null; }
        }
    }

    private void Run()
    {
        try
        {
            while (!disposed && !cancellationToken.IsCancellationRequested)
            {
                wake.Wait(8, cancellationToken);
                if (disposed)
                    return;
                cancellationToken.ThrowIfCancellationRequested();

                var snapshot = capture.Latest;
                if (snapshot.Frame is not { } frame || frame.Sequence == lastSequence)
                    continue;

                var current = Volatile.Read(ref request);
                var scan = current.Stage is FishingStage.Bite or FishingStage.Reel
                    ? fish?.EarlyScan : null;
                if (scan is not null && scan.Matches(frame))
                {
                    if (scan.Tab is { } tab &&
                        Stopwatch.GetElapsedTime(tab.Frame.CapturedAtTimestamp) < TimeSpan.FromSeconds(1))
                        continue; // Keep the first effective Tab available until the main loop takes it.
                    current = current with
                    {
                        Stage = FishingStage.Reel,
                        BackgroundInference = true,
                        DetectFish = true,
                        DetectLine = !useCoast,
                        DetectCoast = useCoast,
                        LineRadius = scan.WhiteLineRadius ?? current.LineRadius,
                        SearchRegion = scan.Request.SearchRegion,
                        ShowPreview = false
                    };
                }
                else
                    scan = null;

                if (frame.Sequence <= lastSequence)
                    continue;
                lastSequence = frame.Sequence;
                var producedAt = clock.Elapsed;

                var result = current.BackgroundInference
                    ? DetectInBackground(frame, current, producedAt, scan)
                    : Detect(frame, current, producedAt);
                if (result is null || (scan is not null && !ReferenceEquals(fish?.EarlyScan, scan)))
                    continue;
                Volatile.Write(ref latest, result);
                ReleasePublished();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            Volatile.Write(ref failure, error);
        }
    }

    private FishingDetectionSnapshot? Detect(CapturedFrame frame, FishingDetectionRequest current, TimeSpan producedAt)
    {
        Discard(ref pendingFish);
        Discard(ref pendingPatrol);
        var fishTask = current.DetectFish ? fish?.DetectAsync(frame, current) : null;
        var patrolTask = current.DetectLine || current.DetectCoast ? patrolWorker?.DetectAsync(frame, current) : null;

        // A slow inference from Drag must not delay the first template check in Bite.
        if (allowBackgroundInference)
        {
            while (fishTask is { IsCompleted: false } || patrolTask is { IsCompleted: false })
            {
                if (Volatile.Read(ref request).BackgroundInference || disposed)
                {
                    IgnoreFailure(fishTask);
                    IgnoreFailure(patrolTask);
                    return null;
                }
                wake.Wait(8, cancellationToken);
            }
        }
        var patrol = patrolTask?.WaitAsync(cancellationToken).GetAwaiter().GetResult() ?? default;
        var fishResult = fishTask?.WaitAsync(cancellationToken).GetAwaiter().GetResult() ?? default;
        return DetectCues(frame, current, producedAt, fishResult.Detections, null) with
        {
            Direction = patrol.Direction,
            Coast = patrol.Coast,
            Patrol = patrol.Preview,
            LineReady = patrol.Ready,
            ModelError = fishResult.ModelError ?? patrol.ModelError
        };
    }

    private FishingDetectionSnapshot DetectInBackground(CapturedFrame frame, FishingDetectionRequest current,
        TimeSpan producedAt, PostBiteFishScan? scan)
    {
        scan?.ObserveFrameForTiming(frame,
            pendingFish is { Task.IsCompleted: false } work ? work.Cues.FrameSequence : null);
        var cues = DetectCues(frame, current, producedAt, default, scan);
        if (scan is not null)
        {
            if (scan.CanFinishReel(cues.Observation))
            {
                scan.FreezeAtTab(cues);
                return cues;
            }
            if (cues.Observation.NewCatch)
                scan.PublishLine(new(frame, null, Blocked: true));
        }

        var fishResult = TakeCompleted(ref pendingFish, cues);
        var patrolResult = TakeCompleted(ref pendingPatrol, cues);
        if (scan is not null && scan.Tab is null && !cues.Observation.NewCatch &&
            ReferenceEquals(fish?.EarlyScan, scan))
        {
            if (fishResult is { } item && CanUseForView(scan, item.Cues))
            {
                var result = item.Result;
                var detections = result.Detections;
                scan.Publish(item.Cues with
                {
                    Detections = detections,
                    Observation = item.Cues.Observation with { Fish = detections.Fish, Float = detections.Float },
                    PostBiteFishFound = result.Scanned ? detections.Fish.HasValue : null
                });
                fish?.ReportFirstScan(scan, item.Cues.Frame, item.SubmittedAt, result);
            }
            if (patrolResult is { Result.ScannedLine: true } patrol && scan.WhiteLineRadius.HasValue &&
                !scan.FishHitPending && CanUseForView(scan, patrol.Cues))
                scan.PublishLine(new(patrol.Cues.Frame, patrol.Result.Direction, Blocked: false));
        }

        // Each model takes a fresh frame only when its previous job is done.
        var canSubmit = scan is null || scan.CanScan(frame, Stopwatch.GetTimestamp());
        if (canSubmit && pendingFish is null && current.DetectFish && fish is not null)
        {
            var submittedAt = scan is not null ? Stopwatch.GetTimestamp() : 0;
            pendingFish = new(cues, fish.DetectAsync(frame, current), submittedAt);
        }
        if (canSubmit && pendingPatrol is null && (current.DetectLine || current.DetectCoast) && patrolWorker is not null)
            pendingPatrol = new(cues, patrolWorker.DetectAsync(frame, current));

        return cues with { ModelError = fishResult?.Result.ModelError ?? patrolResult?.Result.ModelError };
    }

    private static bool CanUseForView(PostBiteFishScan scan, FishingDetectionSnapshot cues) =>
        !cues.Observation.NewCatch && scan.CanScan(cues.Frame, Stopwatch.GetTimestamp()) &&
        Stopwatch.GetElapsedTime(cues.Frame.CapturedAtTimestamp) < TimeSpan.FromSeconds(1);

    private static (FishingDetectionSnapshot Cues, TResult Result, long SubmittedAt)? TakeCompleted<TResult>(
        ref Pending<TResult>? pending, FishingDetectionSnapshot current)
    {
        if (pending is not { Task.IsCompleted: true } work)
            return null;
        pending = null;
        if (work.Cues.Stage != current.Stage || !ReferenceEquals(work.Cues.PostBiteScan, current.PostBiteScan) ||
            (work.Cues.Frame.Window, work.Cues.Frame.ProcessId) != (current.Frame.Window, current.Frame.ProcessId))
        {
            _ = work.Task.Exception;
            return null;
        }
        return (work.Cues, work.Task.GetAwaiter().GetResult(), work.SubmittedAt);
    }

    private static void Discard<TResult>(ref Pending<TResult>? pending)
    {
        if (pending is not { } work)
            return;
        pending = null;
        IgnoreFailure(work.Task);
    }

    private static void IgnoreFailure(Task? work)
    {
        _ = work?.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private FishingDetectionSnapshot DetectCues(CapturedFrame frame, FishingDetectionRequest current,
        TimeSpan producedAt, FishingDetections detections, PostBiteFishScan? scan)
    {
        // 监听节流放在检测线程内：主循环每十几毫秒就会重发请求，
        // 若在主循环侧计时，检测线程处理该帧时往往已看不到这一拍的 true。
        var listen = current.ListenForBite && clock.Elapsed >= nextBiteScan;
        if (listen)
            nextBiteScan = clock.Elapsed + TimeSpan.FromMilliseconds(150);
        var observation = Observe(frame, current, detections, listen, out var biteElapsed);
        if (!current.DetectNavigationTab)
        {
            nextNavigationTabScan = TimeSpan.Zero;
            navigationTabVisible = null;
            navigationTabCheckedAt = TimeSpan.Zero;
            navigationTabStage = null;
        }
        else if (vision is not null && clock.Elapsed >= nextNavigationTabScan)
        {
            navigationTabVisible = vision.DetectTool(frame);
            navigationTabCheckedAt = clock.Elapsed;
            navigationTabStage = current.Stage;
            // 等咬钩和拉线阶段快扫（100ms）；其余阶段 200ms 一次。
            var tabScanMilliseconds = current.Stage is FishingStage.Bite or FishingStage.Reel ? 100 : 200;
            nextNavigationTabScan = navigationTabCheckedAt + TimeSpan.FromMilliseconds(tabScanMilliseconds);
        }
        if (!current.DetectFriendshipPrompt)
        {
            nextFriendshipPromptScan = TimeSpan.Zero;
            friendshipPromptVisible = null;
            friendshipPromptCheckedAt = TimeSpan.Zero;
        }
        else if (vision is not null && clock.Elapsed >= nextFriendshipPromptScan)
        {
            friendshipPromptVisible = vision.DetectFriendshipPrompt(frame);
            friendshipPromptCheckedAt = clock.Elapsed;
            nextFriendshipPromptScan = friendshipPromptCheckedAt + TimeSpan.FromSeconds(5);
        }

        return new FishingDetectionSnapshot(frame.Sequence, Stopwatch.GetTimestamp(), producedAt, frame,
            detections, null, null, observation, null, current.SearchRegion,
            false, biteElapsed, navigationTabVisible, navigationTabCheckedAt,
            friendshipPromptVisible, friendshipPromptCheckedAt, null)
        {
            Stage = current.Stage,
            NavigationTabStage = navigationTabStage,
            PostBiteScan = scan
        };
    }

    private PatrolInference DetectPatrol(CapturedFrame frame, FishingDetectionRequest current)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var modelError = RouteLineModel(current);
        var preview = current.ShowPreview ? new PatrolPreview() : null;
        var ready = line?.Model is not null || findWhiteLine is not null || findCoastline is not null;
        var direction = current.DetectLine && ready ? FindLine(frame, current.LineThreshold, current.LineRadius, preview) : null;
        var coast = current.DetectCoast
            ? findCoastline is { } detect ? detect(frame) : line?.Model?.ObserveCoastline(frame, lineOptions, coastOptions, preview)
            : null;
        return new(direction, coast, preview, ready, modelError, current.DetectLine && ready);
    }

    /// <summary>
    /// 处理模型路由。轮询失败但已有可用模型时保留旧模型并把原因带回快照；
    /// 首次加载即失败则抛出，由主循环终止模块（与原实现一致）。
    /// </summary>
    private string? RouteLineModel(FishingDetectionRequest current)
    {
        string? error = null;
        if ((current.DetectLine || current.DetectCoast) && current.LineModel is { } lineModel &&
            line is not null && line.Poll(ResolveLineModel(lineModel)) is { } lineError)
        {
            if (line.Current is null)
                throw new InvalidOperationException($"巡线分割初始化失败：{lineError.Message}", lineError);
            error = $"巡线分割切换失败，已保留原会话：{lineError.Message}";
        }

        return error;
    }

    private InferenceOptions ResolveLineModel(InferenceOptions lineModel) =>
        useCoast && coastOptions.Model is { Length: > 0 } model
            ? lineModel with { Model = model }
            : lineModel;

    private WhiteLineSample? FindLine(CapturedFrame frame, float threshold, int radius, PatrolPreview? preview) =>
        findWhiteLine is { } detect ? detect(frame, radius) : line?.Model?.FindWhiteLine(frame, threshold, lineOptions, radius, preview);

    private FishingFrame Observe(CapturedFrame frame, FishingDetectionRequest current, FishingDetections detections,
        bool listen, out TimeSpan? elapsed)
    {
        elapsed = null;
        if (observeCues is { } observe)
            return observe(frame, current.Stage) with { Fish = detections.Fish, Float = detections.Float };
        if (vision is null)
            return new FishingFrame(detections.Fish, detections.Float, false, false, false);

        // 只有咬钩阶段或主动监听时才需要精确的识别耗时，其余阶段保留观察结果但不计时。
        if (current.Stage is not (FishingStage.Bite or FishingStage.Reel) && !listen)
            return vision.Observe(frame, current.Stage, detections.Fish, detections.Float, listen);

        var startedAt = Stopwatch.GetTimestamp();
        var result = vision.Observe(frame, current.Stage, detections.Fish, detections.Float, listen, cancellationToken);
        elapsed = Stopwatch.GetElapsedTime(startedAt);
        return result;
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        fish?.EndPostBite();
        Release();
        ReleasePublished();
        if (worker.IsAlive)
            worker.Join(TimeSpan.FromSeconds(2));
        patrolWorker?.Dispose();
        wake.Dispose();
        published.Dispose();
    }
}
