using System.Diagnostics;
using XXB.Core.Abstractions;
using XXB.Core.Fishing;
using XXB.Windows.Inference;

namespace XXB.Desktop.Session;

internal readonly record struct FishInference(FishingDetections Detections, bool Scanned, string? ModelError = null)
{
    public long StartedAt { get; init; }
    public long FinishedAt { get; init; }
}

internal sealed record PostBiteLineFrame(CapturedFrame Frame, WhiteLineSample? Line, bool Blocked);

internal sealed class PostBiteFishScan(CapturedFrame biteFrame, long detectedAt, FishingDetectionRequest request,
    Func<TimeSpan>? reelElapsed = null)
{
    private static readonly long DelayTicks = Stopwatch.Frequency * 500 / 1000;
    private int whiteLineRadius = int.MinValue;
    private FishingDetectionSnapshot? latest;
    private FishingDetectionSnapshot? tab;
    private PostBiteLineFrame? latestLine;
    // Timing is only sampled and consumed by the detection thread.
    private (long Sequence, long CapturedAt, long SeenAt, long? PendingSequence)? firstFrame;
    private bool timingReported;

    public long DetectedAt { get; } = detectedAt;
    public long StartsAt { get; } = detectedAt + DelayTicks;
    public FishingDetectionRequest Request { get; } = request;

    public int? WhiteLineRadius
    {
        get
        {
            var radius = Volatile.Read(ref whiteLineRadius);
            return radius == int.MinValue ? null : radius;
        }
        set => Volatile.Write(ref whiteLineRadius, value ?? int.MinValue);
    }

    public FishingDetectionSnapshot? Latest => Volatile.Read(ref latest);
    public void Publish(FishingDetectionSnapshot snapshot) => Volatile.Write(ref latest, snapshot);
    public FishingDetectionSnapshot? Tab => Volatile.Read(ref tab);
    public void FreezeAtTab(FishingDetectionSnapshot snapshot) => Volatile.Write(ref tab, snapshot);
    public PostBiteLineFrame? LatestLine => Volatile.Read(ref latestLine);
    public void PublishLine(PostBiteLineFrame result) => Volatile.Write(ref latestLine, result);
    public bool FishHitPending => Latest?.PostBiteFishFound == true;

    public bool Matches(CapturedFrame frame) => (frame.Window, frame.ProcessId) == (biteFrame.Window, biteFrame.ProcessId);

    public bool CanScan(CapturedFrame frame, long now) => now >= StartsAt &&
        frame.Sequence > biteFrame.Sequence && frame.CapturedAtTimestamp >= StartsAt && Matches(frame);

    public void ObserveFrameForTiming(CapturedFrame frame, long? pendingSequence)
    {
        if (firstFrame is not null)
            return;

        var seenAt = Stopwatch.GetTimestamp();
        if (CanScan(frame, seenAt))
            firstFrame = (frame.Sequence, frame.CapturedAtTimestamp, seenAt, pendingSequence);
    }

    public PostBiteFishTiming? TakeFirstTiming(CapturedFrame frame, long submittedAt, FishInference result)
    {
        if (timingReported || firstFrame is not { } first)
            return null;

        timingReported = true;
        return new(first.Sequence, SinceBite(first.CapturedAt), SinceBite(first.SeenAt), first.PendingSequence,
            frame.Sequence, SinceBite(frame.CapturedAtTimestamp), SinceBite(submittedAt),
            SinceBite(result.StartedAt), SinceBite(result.FinishedAt), result.Scanned);
    }

    private TimeSpan SinceBite(long timestamp) => Stopwatch.GetElapsedTime(DetectedAt, timestamp);

    public bool CanFinishReel(FishingFrame frame) => FishingCycle.CanFinishReelOnTab(frame,
        reelElapsed?.Invoke() ?? Stopwatch.GetElapsedTime(DetectedAt));
}

internal readonly record struct PostBiteFishTiming(
    long FirstFrameSequence, TimeSpan FirstFrameCaptured, TimeSpan FirstFrameSeen, long? PendingFrameSequence,
    long FrameSequence, TimeSpan FrameCaptured, TimeSpan Submitted, TimeSpan Started, TimeSpan Finished, bool Scanned);

internal sealed class FishingFishWorker : IDisposable
{
    private readonly FishingFrameWorker<FishInference> worker;
    private readonly Action<PostBiteFishTiming>? logTiming;
    private PostBiteFishScan? earlyScan;

    public FishingFishWorker(WorkingSession.YoloRoute model, CancellationToken cancellationToken,
        Action<PostBiteFishTiming> logTiming)
        : this((frame, request) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return InferWithModel(model, frame, request);
        }, cancellationToken, logTiming, model)
    {
    }

    public FishingFishWorker(Func<CapturedFrame, FishingDetectionRequest, FishInference> infer,
        CancellationToken cancellationToken, Action<PostBiteFishTiming>? logTiming = null, IDisposable? modelOwner = null)
    {
        this.logTiming = logTiming;
        worker = new("XXB fishing fish inference", (frame, request) =>
        {
            var started = Stopwatch.GetTimestamp();
            return infer(frame, request) with { StartedAt = started, FinishedAt = Stopwatch.GetTimestamp() };
        }, cancellationToken, modelOwner);
    }

    public Task<FishInference> DetectAsync(CapturedFrame frame, FishingDetectionRequest request) =>
        worker.DetectAsync(frame, request);

    public PostBiteFishScan? EarlyScan => Volatile.Read(ref earlyScan);
    public void BeginPostBite(PostBiteFishScan scan) => Volatile.Write(ref earlyScan, scan);
    public void EndPostBite() => Volatile.Write(ref earlyScan, null);

    public void ReportFirstScan(PostBiteFishScan scan, CapturedFrame frame, long submittedAt, FishInference result)
    {
        if (logTiming is not null && scan.TakeFirstTiming(frame, submittedAt, result) is { } timing)
            logTiming(timing);
    }

    private static FishInference InferWithModel(WorkingSession.YoloRoute route, CapturedFrame frame,
        FishingDetectionRequest request)
    {
        string? modelError = null;
        if (request.FishModel is { } requested && route.Poll(requested) is { } error)
        {
            if (route.Current is null)
                throw new InvalidOperationException($"找鱼检测初始化失败：{error.Message}", error);
            modelError = $"找鱼检测切换失败，已保留原会话：{error.Message}";
        }

        if (route.Model is not { } model)
            return new(default, false, modelError);

        var detections = model.DetectDetailed(frame, request.FishThreshold, request.FloatThreshold,
            request.AlternateFloatThreshold, request.ShowPreview, request.SearchRegion,
            request.OverlapThreshold, request.IncludeFishCandidates);
        return new(detections, CaptureCoordinateMapper.TryGetClientArea(frame, out _), modelError);
    }

    public void Dispose()
    {
        EndPostBite();
        worker.Dispose();
    }
}
