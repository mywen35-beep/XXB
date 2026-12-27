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
/// 独立的钓鱼检测线程：合并同帧鱼推理、白线/海岸分割、咬钩与 Tab 模板的结果。
/// 主循环的处理因此与推理流水线重叠：处理第 N 帧时，检测线程已在算第 N+1 帧。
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
    private readonly CancellationToken cancellationToken;
    private readonly Func<CapturedFrame, int, WhiteLineSample?>? findWhiteLine;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Thread worker;
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly SemaphoreSlim published = new(0, 1);

    private FishingDetectionRequest request = new();
    private FishingDetectionSnapshot? latest;
    private long lastSequence = -1;
    private PostBiteFishScan? consumedEarlyScan;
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
        Func<CapturedFrame, int, WhiteLineSample?>? findWhiteLine = null)
    {
        this.capture = capture;
        this.fish = fish;
        this.line = line;
        this.vision = vision;
        this.lineOptions = lineOptions;
        this.coastOptions = coastOptions;
        this.useCoast = useCoast;
        this.cancellationToken = cancellationToken;
        this.findWhiteLine = findWhiteLine;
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
                FishInference? firstFish = null;
                var scan = current.Stage is FishingStage.Bite or FishingStage.Reel
                    ? fish?.EarlyScan : null;
                if (scan is not null && scan.Matches(frame))
                {
                    // A bite notification supplies the camera request even if the reel loop is still busy.
                    var radius = scan.WhiteLineRadius;
                    var ready = scan.CanScan(frame, Stopwatch.GetTimestamp());
                    current = current with
                    {
                        Stage = current.Stage == FishingStage.Bite ? FishingStage.Reel : current.Stage,
                        DetectFish = ready,
                        DetectLine = radius.HasValue && ready,
                        DetectCoast = false,
                        LineRadius = radius ?? current.LineRadius,
                        SearchRegion = scan.Request.SearchRegion
                    };
                    if (ready && !ReferenceEquals(consumedEarlyScan, scan))
                    {
                        var earlyResult = scan.Completion.Task.WaitAsync(cancellationToken).GetAwaiter().GetResult();
                        consumedEarlyScan = scan;
                        if (!ReferenceEquals(fish?.EarlyScan, scan) || capture.Latest.Frame is not { } live ||
                            !scan.Matches(live))
                            continue;
                        // Check Tab and the other cues on the exact frame used by the independently scheduled inference.
                        if (earlyResult is not null && earlyResult.Frame.Sequence > lastSequence &&
                            Stopwatch.GetElapsedTime(earlyResult.Frame.CapturedAtTimestamp) < TimeSpan.FromSeconds(1))
                        {
                            frame = earlyResult.Frame;
                            firstFish = earlyResult.Inference;
                        }
                        else
                            frame = live;
                    }
                }
                else
                    scan = null;

                if (frame.Sequence <= lastSequence)
                    continue;
                lastSequence = frame.Sequence;
                var producedAt = clock.Elapsed;

                var result = Detect(frame, current, producedAt, firstFish, scan);
                if (scan is not null && !ReferenceEquals(fish?.EarlyScan, scan))
                    continue;
                scan?.Publish(result);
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
        finally
        {
            line?.Dispose();
        }
    }

    private FishingDetectionSnapshot Detect(CapturedFrame frame, FishingDetectionRequest current, TimeSpan producedAt,
        FishInference? firstFish, PostBiteFishScan? scan)
    {
        var wantsPatrol = current.DetectLine || current.DetectCoast;
        var patrolPreview = current.ShowPreview && wantsPatrol ? new PatrolPreview() : null;

        var modelError = RouteLineModel(current);

        var fishTask = firstFish is { } completed ? Task.FromResult(completed)
            : current.DetectFish && fish is not null ? fish.DetectAsync(frame, current) : Task.FromResult(default(FishInference));

        if (scan is not null)
            scan.TrackFish(fishTask);

        TimeSpan? biteElapsed = null;
        var earlyObservation = scan is not null
            ? Observe(frame, current, default, listen: false, out biteElapsed) : (FishingFrame?)null;
        var whiteLineScanned = scan is not null && current.DetectLine && LineAvailable;
        if (earlyObservation?.NewCatch == true)
            scan?.PublishLine(new(frame, null, Blocked: true));

        // The fish worker runs in parallel; this worker owns patrol inference until its last request completes.
        cancellationToken.ThrowIfCancellationRequested();
        var direction = current.DetectLine && LineAvailable
            ? FindLine(frame, current.LineThreshold, current.LineRadius, patrolPreview) : null;
        var coastline = current.DetectCoast
            ? line?.Model?.ObserveCoastline(frame, lineOptions, coastOptions, patrolPreview) : null;
        if (scan is not null && whiteLineScanned)
        {
            if (earlyObservation?.NewCatch != true)
            {
                if (!scan.FishHitPending)
                    scan.PublishLine(new(frame, direction, Blocked: false));
                SteerWhileWaitingForFish(frame, current, scan, fishTask);
            }
        }

        var fishResult = fishTask.WaitAsync(cancellationToken).GetAwaiter().GetResult();
        cancellationToken.ThrowIfCancellationRequested();

        var detections = fishResult.Detections;
        modelError = fishResult.ModelError ?? modelError;
        // 监听节流放在检测线程内：主循环每十几毫秒就会重发请求，
        // 若在主循环侧计时，检测线程处理该帧时往往已看不到这一拍的 true。
        var listen = current.ListenForBite && clock.Elapsed >= nextBiteScan;
        if (listen)
            nextBiteScan = clock.Elapsed + TimeSpan.FromMilliseconds(150);
        var observation = earlyObservation is { } cues
            ? cues with { Fish = detections.Fish, Float = detections.Float }
            : Observe(frame, current, detections, listen, out biteElapsed);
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
            detections, direction, coastline, observation, patrolPreview, current.SearchRegion,
            LineAvailable, biteElapsed, navigationTabVisible, navigationTabCheckedAt,
            friendshipPromptVisible, friendshipPromptCheckedAt, modelError)
        {
            Stage = current.Stage,
            NavigationTabStage = navigationTabStage,
            PostBiteScan = scan,
            PostBiteWhiteLineScanned = whiteLineScanned,
            PostBiteFishFound = scan is not null && fishResult.Scanned
                ? detections.Fish.HasValue
                : null
        };
    }

    private bool LineAvailable => line?.Model is not null || findWhiteLine is not null;

    // Newer line samples can steer while the fish result for this frame is pending.
    private void SteerWhileWaitingForFish(CapturedFrame frame, FishingDetectionRequest current, PostBiteFishScan scan,
        Task<FishInference> fishTask)
    {
        var lastLineSequence = frame.Sequence;
        while (!fishTask.IsCompleted && !disposed && !cancellationToken.IsCancellationRequested &&
            ReferenceEquals(fish?.EarlyScan, scan) && scan.WhiteLineRadius is { } radius)
        {
            if (capture.Latest.Frame is not { } live || !scan.Matches(live))
                break;
            if (live.Sequence <= lastLineSequence)
            {
                wake.Wait(8, cancellationToken);
                continue;
            }
            lastLineSequence = live.Sequence;
            if (vision?.DetectNewCatchDialogue(live, cancellationToken) == true)
            {
                scan.PublishLine(new(live, null, Blocked: true));
                break;
            }
            if (fishTask.IsCompleted)
                break;
            var sample = FindLine(live, current.LineThreshold, radius, preview: null);
            if (!scan.FishHitPending)
                scan.PublishLine(new(live, sample, Blocked: false));
        }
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
        wake.Dispose();
        published.Dispose();
    }
}
