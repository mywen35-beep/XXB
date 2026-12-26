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
    public bool PostBiteSearchActive { get; init; }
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
    public bool IsPostBiteSearch { get; init; }
    public bool PostBiteFishScanDeferred { get; init; }
    public bool? PostBiteFishFound { get; init; }
    public bool PostBiteWhiteLineScanned { get; init; }
}

/// <summary>
/// 独立的钓鱼检测线程：持续消费最新采集帧，完成鱼检测、白线/海岸分割、咬钩识别与 Tab 图像检测，
/// 把结果写进带时间戳的快照。模型路由与生命周期由本线程独占，主循环不再触碰模型。
/// 主循环的处理因此与推理流水线重叠：处理第 N 帧时，检测线程已在算第 N+1 帧。
/// </summary>
internal sealed class FishingDetectionLoop : IDisposable
{
    private readonly SharedCapture capture;
    private readonly WorkingSession.YoloRoute? fish;
    private readonly WorkingSession.YoloRoute? line;
    private readonly FishingVision? vision;
    private readonly WhiteLineOptions lineOptions;
    private readonly CoastlineOptions coastOptions;
    private readonly bool useCoast;
    private readonly CancellationToken cancellationToken;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Thread worker;
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly SemaphoreSlim published = new(0, 1);

    private FishingDetectionRequest request = new();
    private FishingDetectionSnapshot? latest;
    private long lastSequence = -1;
    private TimeSpan nextBiteScan;
    private TimeSpan nextNavigationTabScan;
    private bool? navigationTabVisible;
    private TimeSpan navigationTabCheckedAt;
    private FishingStage? navigationTabStage;
    private TimeSpan nextFriendshipPromptScan;
    private bool? friendshipPromptVisible;
    private TimeSpan friendshipPromptCheckedAt;
    private Exception? failure;
    private bool disposed;

    public FishingDetectionLoop(SharedCapture capture, WorkingSession.YoloRoute? fish, WorkingSession.YoloRoute? line,
        FishingVision? vision, WhiteLineOptions lineOptions,
        CoastlineOptions coastOptions, bool useCoast, CancellationToken cancellationToken)
    {
        this.capture = capture;
        this.fish = fish;
        this.line = line;
        this.vision = vision;
        this.lineOptions = lineOptions;
        this.coastOptions = coastOptions;
        this.useCoast = useCoast;
        this.cancellationToken = cancellationToken;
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
            while (!cancellationToken.IsCancellationRequested)
            {
                wake.Wait(8, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();

                var snapshot = capture.Latest;
                if (snapshot.Frame is not { } frame || frame.Sequence == lastSequence)
                    continue;

                lastSequence = frame.Sequence;
                var current = Volatile.Read(ref request);
                var producedAt = clock.Elapsed;

                var result = Detect(frame, current, producedAt);
                if (result is not null)
                {
                    Volatile.Write(ref latest, result);
                    ReleasePublished();
                }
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
        var wantsPatrol = current.DetectLine || current.DetectCoast;
        var patrolPreview = current.ShowPreview && wantsPatrol ? new PatrolPreview() : null;

        var modelError = RouteModels(current);

        var lineTask = DetectLine(frame, current, patrolPreview);
        var coastTask = DetectCoast(frame, current, patrolPreview);
        var fishTask = DetectFish(frame, current);

        Task.WhenAll(lineTask, coastTask, fishTask).GetAwaiter().GetResult();
        cancellationToken.ThrowIfCancellationRequested();

        var detections = fishTask.Result;
        // 监听节流放在检测线程内：主循环每十几毫秒就会重发请求，
        // 若在主循环侧计时，检测线程处理该帧时往往已看不到这一拍的 true。
        var listen = current.ListenForBite && clock.Elapsed >= nextBiteScan;
        if (listen)
            nextBiteScan = clock.Elapsed + TimeSpan.FromMilliseconds(150);
        TimeSpan? biteElapsed = null;
        var observation = Observe(frame, current, detections, listen, out biteElapsed);
        var postBiteSearch = current.Stage == FishingStage.Search && current.PostBiteSearchActive;
        if (postBiteSearch)
            observation = observation with { Tool = vision?.DetectTool(frame) == true };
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
            // 等咬钩和拉线阶段快扫（100ms）；其余阶段 500ms 一次，省开销。
            var tabScanMilliseconds = current.Stage is FishingStage.Bite or FishingStage.Reel ? 100 : 500;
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
            detections, lineTask.Result, coastTask.Result, observation, patrolPreview, current.SearchRegion,
            line?.Model is not null, biteElapsed, navigationTabVisible, navigationTabCheckedAt,
            friendshipPromptVisible, friendshipPromptCheckedAt, modelError)
        {
            Stage = current.Stage,
            NavigationTabStage = navigationTabStage,
            IsPostBiteSearch = postBiteSearch,
            PostBiteFishScanDeferred = current.PostBiteSearchActive && !current.DetectFish,
            PostBiteWhiteLineScanned = current.PostBiteSearchActive && current.DetectLine &&
                line?.Model is not null,
            PostBiteFishFound = current.PostBiteSearchActive && current.DetectFish &&
                fish?.Model is not null && CaptureCoordinateMapper.TryGetClientArea(frame, out _)
                ? detections.Fish.HasValue
                : null
        };
    }

    /// <summary>
    /// 处理模型路由。轮询失败但已有可用模型时保留旧模型并把原因带回快照；
    /// 首次加载即失败则抛出，由主循环终止模块（与原实现一致）。
    /// </summary>
    private string? RouteModels(FishingDetectionRequest current)
    {
        string? error = null;
        if (fish is not null && current.DetectFish && current.FishModel is { } fishModel)
        {
            if (fish.Poll(fishModel) is { } fishError)
            {
                if (fish.Current is null)
                    throw new InvalidOperationException($"找鱼检测初始化失败：{fishError.Message}", fishError);
                error = $"找鱼检测切换失败，已保留原会话：{fishError.Message}";
            }
        }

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

    private Task<WhiteLineSample?> DetectLine(CapturedFrame frame, FishingDetectionRequest current, PatrolPreview? preview)
    {
        if (!current.DetectLine || line?.Model is not { } model)
            return Task.FromResult<WhiteLineSample?>(null);

        var threshold = current.LineThreshold;
        var radius = current.LineRadius;
        return Task.Run(() => model.FindWhiteLine(frame, threshold, lineOptions, radius, preview), cancellationToken);
    }

    private Task<CoastlineObservation?> DetectCoast(CapturedFrame frame, FishingDetectionRequest current, PatrolPreview? preview)
    {
        if (!current.DetectCoast || line?.Model is not { } model)
            return Task.FromResult<CoastlineObservation?>(null);

        return Task.Run<CoastlineObservation?>(() => model.ObserveCoastline(frame, lineOptions, coastOptions,
            preview), cancellationToken);
    }

    private Task<FishingDetections> DetectFish(CapturedFrame frame, FishingDetectionRequest current)
    {
        if (!current.DetectFish || fish?.Model is not { } model)
            return Task.FromResult(default(FishingDetections));

        return Task.Run(() => model.DetectDetailed(frame, current.FishThreshold, current.FloatThreshold,
            current.AlternateFloatThreshold, current.ShowPreview, current.SearchRegion,
            current.OverlapThreshold, current.IncludeFishCandidates), cancellationToken);
    }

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
        Release();
        ReleasePublished();
        if (worker.IsAlive)
            worker.Join(TimeSpan.FromSeconds(2));
        wake.Dispose();
        published.Dispose();
    }
}
